using System.Numerics;

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// Where the bevels of an outline's edges meet before they reach their full size: the creases of the surface a
/// mitred inward offset of the outline sweeps out, up to a given offset.
/// </summary>
/// <remarks>
/// <para>
/// Every edge of the outline moves inward at one unit of distance per unit of offset and stays parallel to
/// itself, and neighbouring edges stay joined at a point that runs along the line halving their corner. The
/// offset at which this front reaches a point is the point's height. An edge is gone when its ends meet, and a
/// concave corner that runs into an edge across from it splits the front there. Each such event is a
/// <see cref="Node"/>, and the path of a corner between two events is an <see cref="Arc"/>.
/// </para>
/// <para>
/// Between the arcs around an edge the height is the distance to the edge's line, so a surface that takes the
/// nodes' heights and has the arcs as triangle edges is the offset's surface exactly.
/// </para>
/// </remarks>
internal sealed class ExtrusionRoof
{
    // The share of the scale within which lengths and offsets count as equal. Two edges that are meant to be parallel
    // differ by the rounding of their points, and a bevel that is off by this much cannot be told from an exact one.
    private const double Tolerance = 2e-3;

    private ExtrusionRoof(List<Node> nodes, List<Arc> arcs, List<Vector2> tops, List<int[]>? topRings, double scale)
    {
        Scale = scale;
        Nodes = nodes;
        Arcs = arcs;
        Tops = tops;
        TopRings = topRings;
    }

    /// <summary>What an arc ends at.</summary>
    public enum EndKind : byte
    {
        /// <summary>A point of the outline, by its index.</summary>
        OutlinePoint,

        /// <summary>A node, by its index in <see cref="Nodes"/>.</summary>
        Node,

        /// <summary>A point where the arc reaches the full size, by its index in <see cref="Tops"/>.</summary>
        Top,
    }

    /// <summary>Gets the points below the full size where arcs meet, in the order of their heights.</summary>
    public List<Node> Nodes { get; }

    /// <summary>Gets the arcs, each from its lower end to its upper end.</summary>
    public List<Arc> Arcs { get; }

    /// <summary>Gets the points where arcs reach the full size.</summary>
    public List<Vector2> Tops { get; }

    /// <summary>
    /// Gets the rings of <see cref="Tops"/> the front makes at the full size, which bound the area the offset leaves
    /// at that size. Each runs as the outline's rings do, with the area on its left as the canvas shows it. Null when
    /// a part of the front there does not close or lies nearer the outline than the full size.
    /// </summary>
    /// <remarks>
    /// A ring that runs as a hole and lies in no ring that runs as an outer one is where the front turned over on
    /// itself. It encloses nothing, so it is left out, and its tops are not numbers, as those of a front that lost
    /// its way are.
    /// </remarks>
    public List<int[]>? TopRings { get; }

    /// <summary>
    /// Gets the length that lengths were told apart against: the size, or how deep the rings go where that is less.
    /// </summary>
    public double Scale { get; }

    /// <summary>
    /// Follows the mitred inward offset of the selected rings of <paramref name="outline"/> up to
    /// <paramref name="size"/>.
    /// </summary>
    /// <param name="outline">The outline.</param>
    /// <param name="selected">For each ring of the outline, whether it takes part. Outer rings take part together
    /// with their holes.</param>
    /// <param name="size">The offset to stop at.</param>
    /// <returns>The roof, or null when the offset cannot be followed.</returns>
    public static ExtrusionRoof? Create(ExtrusionOutline outline, bool[] selected, float size)
    {
        ArgumentNullException.ThrowIfNull(outline);
        ArgumentNullException.ThrowIfNull(selected);
        if (!(size > 0))
            return null;

        var front = new Front(outline, selected, size);
        return front.Run() ? new ExtrusionRoof(front.Nodes, front.Arcs, front.Tops, front.TopRings, front.Scale) : null;
    }

    /// <summary>
    /// The length to tell lengths apart against for a bevel of <paramref name="size"/> on the selected rings: the
    /// size, or how deep the rings go where that is less.
    /// </summary>
    /// <remarks>
    /// The bevels of a strip meet at half its width whatever the size beyond that, so a size far beyond the rings
    /// says nothing about the lengths in them. The area over half the perimeter is the width of a strip, and about
    /// how deep any other shape goes.
    /// </remarks>
    public static double ScaleOf(ExtrusionOutline outline, bool[] selected, double size)
    {
        double area = 0, perimeter = 0;
        for (int r = 0; r < outline.Rings.Length; r++)
        {
            if (!selected[r])
                continue;

            ExtrusionRing ring = outline.Rings[r];
            for (int i = 0; i < ring.Count; i++)
            {
                Vector2 from = outline.Points[ring.Start + i];
                Vector2 to = outline.Points[ring.Start + ((i + 1) % ring.Count)];
                double dx = (double)to.X - from.X, dy = (double)to.Y - from.Y;
                perimeter += Math.Sqrt((dx * dx) + (dy * dy));
                // Twice the area: holes run the other way round, so they come off.
                area += ((double)from.X * to.Y) - ((double)to.X * from.Y);
            }
        }

        double depth = perimeter > 0 ? Math.Abs(area) / perimeter : 0;
        return depth > 0 && depth < size ? depth : size;
    }

    /// <param name="Position">The node's place on the canvas.</param>
    /// <param name="Height">The offset at which the front reaches it, above zero and below the full size.</param>
    public readonly record struct Node(Vector2 Position, double Height);

    public readonly record struct End(EndKind Kind, int Index);

    public readonly record struct Arc(End From, End To);

    private enum EventKind : byte
    {
        // The edge between a corner and the next one is gone.
        Collapse,

        // A concave corner runs into an edge.
        Split,

        // A concave corner has outlived the offsets its splits were looked for up to.
        Search,
    }

    // For a collapse, A and B are the corners at the edge's ends. For a split, A is the corner and B the edge. For
    // a search, A is the corner.
    private readonly record struct Event(EventKind Kind, int A, int B);

    // A corner of the front: the point where the offsets of two edges of the outline meet.
    private struct Corner
    {
        // Where the corner was at Time, and how it moves per unit of offset.
        public double X, Y, Time, VelocityX, VelocityY;

        // The edges of the outline whose offsets end and start here, and the corners before and after along the
        // front.
        public int Incoming, Outgoing, Previous, Next;
        public bool Alive;

        // Whether the corner has its motion yet. The corners of the outline get theirs one after another.
        public bool Moving;
        public End Origin;
    }

    private sealed class Front
    {
        private readonly Vector2[] _points;
        private readonly double _size;
        private readonly double _scale;
        private readonly double _limit;
        private readonly double _closeEnough;

        // The edges of the outline, by the index of the point they start at: a point, the direction, and the normal
        // toward the outline's area.
        private readonly double[] _directionX, _directionY, _normalX, _normalY, _lengths;

        // The point each edge ends at.
        private readonly int[] _ends;

        private readonly List<Corner> _corners;
        private readonly PriorityQueue<Event, double> _events = new();

        // The corners that start a piece of each edge's offset: one per edge, and more once a split cut it.
        private readonly int[] _piece;
        private Dictionary<int, List<int>>? _morePieces;

        // The edges in the cells of a grid over the selected rings.
        private readonly double _gridLeft, _gridTop, _cellSize, _searchStep;
        private readonly int _columns, _rows;
        private readonly int[] _cellStarts, _cellEdges;
        private readonly int[] _seen;
        private int _query;

        private readonly int _edgeCount;

        // The sign of the area an outer ring encloses, as the corners run it.
        private readonly int _outerSign;
        private int _performed;
        private int _budget = int.MaxValue;

        public Front(ExtrusionOutline outline, bool[] selected, float size)
        {
            _points = outline.Points;
            int count = _points.Length;
            _directionX = new double[count];
            _directionY = new double[count];
            _normalX = new double[count];
            _normalY = new double[count];
            _lengths = new double[count];
            _ends = new int[count];
            _piece = new int[count];
            _seen = new int[count];
            _corners = new List<Corner>(count * 2);

            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            var edges = new List<int>(count);
            Array.Fill(_piece, -1);
            for (int r = 0; r < outline.Rings.Length; r++)
            {
                if (!selected[r])
                    continue;

                ExtrusionRing ring = outline.Rings[r];
                if (_outerSign == 0 && !ring.IsHole)
                    _outerSign = Math.Sign(SignedArea(_points.AsSpan(ring.Start, ring.Count)));

                int first = _corners.Count;
                for (int i = 0; i < ring.Count; i++)
                {
                    int index = ring.Start + i;
                    Vector2 from = _points[index];
                    Vector2 to = _points[ring.Start + ((i + 1) % ring.Count)];
                    double dx = (double)to.X - from.X;
                    double dy = (double)to.Y - from.Y;
                    double length = Math.Sqrt((dx * dx) + (dy * dy));
                    _lengths[index] = length;
                    _ends[index] = ring.Start + ((i + 1) % ring.Count);
                    _directionX[index] = dx / length;
                    _directionY[index] = dy / length;
                    // The area lies on the left of a ring as the canvas shows it, with +Y down.
                    _normalX[index] = dy / length;
                    _normalY[index] = -dx / length;
                    minX = Math.Min(minX, from.X);
                    minY = Math.Min(minY, from.Y);
                    maxX = Math.Max(maxX, from.X);
                    maxY = Math.Max(maxY, from.Y);
                    edges.Add(index);

                    _corners.Add(new Corner
                    {
                        X = from.X,
                        Y = from.Y,
                        Incoming = ring.Start + ((i + ring.Count - 1) % ring.Count),
                        Outgoing = index,
                        Previous = first + ((i + ring.Count - 1) % ring.Count),
                        Next = first + ((i + 1) % ring.Count),
                        Alive = true,
                        Origin = new End(EndKind.OutlinePoint, index),
                    });
                    _piece[index] = first + i;
                }
            }

            _edgeCount = edges.Count;
            double extent = _edgeCount > 0 ? Math.Max(maxX - minX, maxY - minY) : 0;
            // Nothing lies farther inside a shape than half its extent, so a larger size changes nothing.
            _size = Math.Min(size, extent);
            _limit = _size * (1 - 1e-7);
            _scale = ScaleOf(outline, selected, _size);
            _closeEnough = _scale * Tolerance;

            // About two edges to a cell.
            _cellSize = Math.Sqrt(Math.Max(extent * extent, 1e-12) * 2 / Math.Max(_edgeCount, 1));
            if (!(_cellSize > 0) || !double.IsFinite(_cellSize))
                _cellSize = 1;

            // A search for splits that goes this far ahead looks at the cells next to the corner's.
            _searchStep = _cellSize / 4;
            _gridLeft = minX;
            _gridTop = minY;
            _columns = _edgeCount > 0 ? Math.Clamp((int)((maxX - minX) / _cellSize) + 1, 1, 4096) : 1;
            _rows = _edgeCount > 0 ? Math.Clamp((int)((maxY - minY) / _cellSize) + 1, 1, 4096) : 1;
            _cellStarts = new int[(_columns * _rows) + 1];
            foreach (int edge in edges)
                ForEachCellOf(edge, cell => _cellStarts[cell + 1]++);
            for (int i = 0; i < _columns * _rows; i++)
                _cellStarts[i + 1] += _cellStarts[i];
            _cellEdges = new int[_cellStarts[^1]];
            var filled = new int[_columns * _rows];
            foreach (int edge in edges)
                ForEachCellOf(edge, cell => _cellEdges[_cellStarts[cell] + filled[cell]++] = edge);
        }

        public double Scale => _scale;

        public List<Node> Nodes { get; } = [];

        public List<Arc> Arcs { get; } = [];

        public List<Vector2> Tops { get; } = [];

        public List<int[]>? TopRings { get; private set; }

        public bool Run()
        {
            if (_edgeCount == 0 || !(_size > 0) || !double.IsFinite(_size))
                return false;

            int initial = _corners.Count;
            for (int i = 0; i < initial; i++)
            {
                if (_corners[i].Alive)
                    Settle(i, 0);
            }

            // Every event removes a corner or cuts an edge's offset, so their number is bounded by the points. A
            // front that keeps going past this has lost its way, and the caller does without a roof.
            _budget = (initial * 16) + 1024;
            while (_events.TryDequeue(out Event next, out double time))
            {
                if (time >= _limit)
                    break;
                if (_performed > _budget)
                    return false;

                if (next.Kind == EventKind.Collapse)
                    Collapse(next.A, next.B, time);
                else if (next.Kind == EventKind.Split)
                    Split(next.A, next.B, time);
                else if (_corners[next.A].Alive)
                    ScheduleSplits(next.A, time);
            }

            if (_performed > _budget)
                return false;

            var topOf = new int[_corners.Count];
            Array.Fill(topOf, -1);
            for (int i = 0; i < _corners.Count; i++)
            {
                Corner corner = _corners[i];
                if (!corner.Alive)
                    continue;

                (double x, double y) = At(corner, _size);
                if (!double.IsFinite(x) || !double.IsFinite(y))
                    continue;

                Tops.Add(new Vector2((float)x, (float)y));
                Arcs.Add(new Arc(corner.Origin, new End(EndKind.Top, Tops.Count - 1)));
                topOf[i] = Tops.Count - 1;
            }

            // What is left of the front at the full size bounds the area that reaches it.
            for (int i = 0; i < _corners.Count; i++)
            {
                if (topOf[i] >= 0 && topOf[_corners[i].Next] >= 0 && _corners[i].Next != i)
                    Arcs.Add(new Arc(new End(EndKind.Top, topOf[i]), new End(EndKind.Top, topOf[_corners[i].Next])));
            }

            TopRings = FollowTopRings(topOf);
            if (TopRings != null)
                LeaveOutTurnedRings(TopRings);

            // An offset reaches no point sooner than the outline lies from it. A node that claims otherwise comes
            // from a front that lost its way there, and is left out with the arcs that end at it.
            double slack = _scale * 0.02;
            for (int i = 0; i < Nodes.Count; i++)
            {
                Node node = Nodes[i];
                if (!IsClear(node.Position.X, node.Position.Y, node.Height - slack))
                    Nodes[i] = node with { Height = double.NaN };
            }

            for (int i = 0; i < Tops.Count; i++)
            {
                if (!float.IsNaN(Tops[i].X) && !IsClear(Tops[i].X, Tops[i].Y, _size - slack))
                {
                    Tops[i] = new Vector2(float.NaN, float.NaN);
                    TopRings = null;
                }
            }

            return true;
        }

        // Leaves out the rings that run as holes and lie in no ring that runs as an outer one: the front turned over on
        // itself there. A ring narrower than what counts as nothing has no way it runs, as where a strip twice the size
        // wide closes at the size, and stays.
        private void LeaveOutTurnedRings(List<int[]> rings)
        {
            // Each top lies on one ring only, so leaving a ring out changes no other ring's points.
            var points = new Vector2[]?[rings.Count];
            var areas = new double[rings.Count];
            var outer = new List<Vector2[]>();
            for (int i = 0; i < rings.Count; i++)
            {
                if (rings[i].Length < 3)
                    continue;

                Vector2[] ring = [.. rings[i].Select(top => Tops[top])];
                points[i] = ring;
                areas[i] = SignedArea(ring);
                if (Math.Sign(areas[i]) == _outerSign)
                    outer.Add(ring);
            }

            int kept = 0;
            for (int i = 0; i < rings.Count; i++)
            {
                if (points[i] is { } ring
                    && Math.Sign(areas[i]) != _outerSign
                    && Math.Abs(areas[i]) > _closeEnough * Perimeter(ring)
                    && !outer.Any(other => Contains(other, ring[0])))
                {
                    foreach (int top in rings[i])
                        Tops[top] = new Vector2(float.NaN, float.NaN);
                    continue;
                }

                rings[kept++] = rings[i];
            }

            rings.RemoveRange(kept, rings.Count - kept);
        }

        private static double SignedArea(ReadOnlySpan<Vector2> ring)
        {
            double area = 0;
            for (int i = 0; i < ring.Length; i++)
            {
                Vector2 a = ring[i], b = ring[(i + 1) % ring.Length];
                area += ((double)a.X * b.Y) - ((double)b.X * a.Y);
            }

            return area;
        }

        private static double Perimeter(Vector2[] ring)
        {
            double length = 0;
            for (int i = 0; i < ring.Length; i++)
                length += Vector2.Distance(ring[i], ring[(i + 1) % ring.Length]);
            return length;
        }

        private static bool Contains(Vector2[] ring, Vector2 point)
        {
            bool inside = false;
            for (int i = 0, j = ring.Length - 1; i < ring.Length; j = i++)
            {
                Vector2 a = ring[i], b = ring[j];
                if ((a.Y > point.Y) != (b.Y > point.Y)
                    && point.X < a.X + ((double)(b.X - a.X) * (point.Y - a.Y) / (b.Y - a.Y)))
                {
                    inside = !inside;
                }
            }

            return inside;
        }

        // The rings the corners alive at the full size make along the front, or null when one of them does not lead
        // back to where it started.
        private List<int[]>? FollowTopRings(int[] topOf)
        {
            var rings = new List<int[]>();
            var visited = new bool[_corners.Count];
            for (int i = 0; i < _corners.Count; i++)
            {
                if (topOf[i] < 0 || visited[i])
                    continue;

                var ring = new List<int>();
                int corner = i;
                while (topOf[corner] >= 0 && !visited[corner])
                {
                    visited[corner] = true;
                    ring.Add(topOf[corner]);
                    corner = _corners[corner].Next;
                }

                if (corner != i)
                    return null;

                rings.Add([.. ring]);
            }

            return rings;
        }

