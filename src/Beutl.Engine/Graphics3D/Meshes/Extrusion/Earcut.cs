// A C# port of mapbox/earcut v3.2.4 (src/earcut.js): https://github.com/mapbox/earcut
// Copyright (c) 2026, Mapbox. Licensed under the ISC License; the notice is in THIRD_PARTY_NOTICES.md.
//
// The algorithm, the order of the functions and the comments follow upstream so the two stay comparable.
// The port differs only where C# requires it:
// - Coordinates are doubles. flatten() and refine() are not ported.
// - The state upstream keeps at module level lives in a Triangulator created for each call, so calls on
//   different threads share nothing.
// - The holes are sorted with a total order whose ties keep the input order. Upstream relies on a stable
//   sort, and on JavaScript's sort reading the NaN slope of a zero-length edge as a tie.
// - The bridge index grows its arrays if its upper bound is ever exceeded, where a typed array would drop
//   the write.

namespace Beutl.Graphics3D.Meshes;

/// <summary>
/// Triangulates polygons with holes by ear clipping, ported from mapbox/earcut v3.2.4.
/// </summary>
internal static class Earcut
{
    // JavaScript's Number.EPSILON (2^-52), which is not double.Epsilon.
    private const double NumberEpsilon = 2.220446049250313e-16;

    /// <summary>
    /// Triangulates a polygon given as a flat array of vertex coordinates.
    /// </summary>
    /// <param name="data">The flat array of vertex coordinates.</param>
    /// <param name="holeIndices">The indices (in vertices, not coordinates) where each hole ring starts.</param>
    /// <param name="dim">The number of coordinates per vertex in <paramref name="data"/>.</param>
    /// <returns>The triangles as triplets of vertex indices into <paramref name="data"/>.</returns>
    public static List<int> Triangulate(ReadOnlySpan<double> data, ReadOnlySpan<int> holeIndices = default, int dim = 2)
    {
        return new Triangulator().Triangulate(data, holeIndices, dim);
    }

    /// <summary>
    /// A vertex in a circular doubly linked list representing a polygon ring. <see cref="Prev"/> and
    /// <see cref="Next"/> are always linked right after the node is created; <see cref="PrevZ"/> and
    /// <see cref="NextZ"/> are the z-order list links and are null at the ends.
    /// </summary>
    private sealed class Node(int i, double x, double y)
    {
        // vertex index in the coordinates array
        public readonly int I = i;

        // vertex coordinates
        public readonly double X = x;
        public readonly double Y = y;

        // previous and next vertex nodes in the polygon ring
        public Node Prev = null!;
        public Node Next = null!;

        // z-order curve value; doubles as the owning block index during EliminateHoles
        public int Z;

        // previous and next nodes in z-order
        public Node? PrevZ;
        public Node? NextZ;
    }

    private sealed class Triangulator
    {
        // edges per block of the hole-bridge index
        private const int K = 16;

        // single-vertex holes to preserve through FilterPoints (steiner points); kept off the Node
        // shape since they're rare — the empty-set fast path means non-steiner inputs pay nothing
        private readonly HashSet<Node> _steiners = [];

        // set by FilterPoints whenever it removes at least one node; read by EarcutLinked's stall
        // handler to decide whether another clip pass is worth attempting before the costlier stages
        private bool _filteredOut;

        // true only while EliminateHoles merges holes, so RemoveNode keeps the block index live (GrowBlock)
        private bool _indexActive;

        private double[] _blockBBox = []; // [minX,minY,maxX,maxY] per block
        private int _numBlocks;
        private Node[] _blockHead = []; // first node of each block's segment
        private Node[] _blockStop = []; // node just past each block's segment (exclusive walk bound)

        // scratch buffers grown on demand: two node-ref arrays that ping-pong during the radix passes,
        // plus parallel z-value arrays so the passes read z from contiguous memory instead of
        // dereferencing each node. 256-entry histogram for 8-bit digits
        private Node[] _sortArr = [];
        private Node[] _sortBuf = [];
        private uint[] _zArr = [];
        private uint[] _zBuf = [];
        private readonly int[] _counts = new int[256];

        public List<int> Triangulate(ReadOnlySpan<double> data, ReadOnlySpan<int> holeIndices, int dim)
        {
            bool hasHoles = holeIndices.Length > 0;
            int outerLen = hasHoles ? holeIndices[0] * dim : data.Length;

            Node? outerNode = LinkedList(data, 0, outerLen, dim, true);
            var triangles = new List<int>();

            if (outerNode == null || outerNode.Next == outerNode.Prev) return triangles;

            double minX = 0, minY = 0, invSize = 0;

            if (hasHoles) outerNode = EliminateHoles(data, holeIndices, outerNode, dim);

            // if the shape is not too simple, we'll use z-order curve hash later; calculate polygon bbox
            if (data.Length > 80 * dim)
            {
                minX = data[0];
                minY = data[1];
                double maxX = minX;
                double maxY = minY;

                for (int i = dim; i < outerLen; i += dim)
                {
                    double x = data[i];
                    double y = data[i + 1];
                    if (x < minX) minX = x;
                    if (y < minY) minY = y;
                    if (x > maxX) maxX = x;
                    if (y > maxY) maxY = y;
                }

                // minX, minY and invSize are later used to transform coords into integers for z-order calculation
                invSize = Math.Max(maxX - minX, maxY - minY);
                invSize = invSize != 0 ? 32767 / invSize : 0;
            }

            EarcutLinked(outerNode, triangles, minX, minY, invSize);

            return triangles;
        }

        // create a circular doubly linked list from polygon points in the specified winding order
        private Node? LinkedList(ReadOnlySpan<double> data, int start, int end, int dim, bool clockwise)
        {
            Node? last = null;

            if (clockwise == (SignedArea(data, start, end, dim) > 0))
            {
                for (int i = start; i < end; i += dim) last = InsertNode(i / dim, data[i], data[i + 1], last);
            }
            else
            {
                for (int i = end - dim; i >= start; i -= dim) last = InsertNode(i / dim, data[i], data[i + 1], last);
            }

            if (last != null && PointEquals(last, last.Next))
            {
                RemoveNode(last);
                last = last.Next;
            }

            return last;
        }

        // Remove collinear or coincident points; removability depends only on a node's immediate
        // neighbors, so we sweep forward and re-check the predecessor after each removal. With no `end`
        // we sweep the whole ring, lapping until nothing is removable (the fixpoint the clipper needs).
        // With an explicit `end` we heal only the dirty window around a bridge/diagonal cut, stopping at
        // `end` rather than lapping — O(window) instead of O(ring).
        private Node FilterPoints(Node start, Node? end = null)
        {
            end ??= start;
            bool full = end == start;

            Node p = start;
            bool again;
            do
            {
                again = false;
                if (p != p.Next && (_steiners.Count == 0 || !_steiners.Contains(p)) &&
                    (PointEquals(p, p.Next) || Area(p.Prev, p, p.Next) == 0))
                {
                    if (full || p == end) end = p.Prev; // pull the stop bound back past the removal
                    _filteredOut = true;
                    RemoveNode(p);
                    p = p.Prev; // re-check the predecessor
                    again = true;
                }
                else if (full || p != end)
                {
                    p = p.Next;
                    again = !full; // local heal: keep looping until the sweep reaches end
                }
            } while (again || p != end);

            return end;
        }

        // main ear slicing loop which triangulates a polygon (given as a linked list)
        private void EarcutLinked(Node ear, List<int> triangles, double minX, double minY, double invSize)
        {
            bool hashed = IsTruthy(invSize);

            // interlink polygon nodes in z-order
            if (hashed) IndexCurve(ear, minX, minY, invSize);

            Node stop = ear;
            bool cured = false;

            // iterate through ears, slicing them one by one
            while (ear.Prev != ear.Next)
            {
                Node prev = ear.Prev;
                Node next = ear.Next;

                if (Area(prev, ear, next) < 0 && (hashed ? IsEarHashed(ear, minX, minY, invSize) : IsEar(ear)))
                {
                    // cut off the triangle
                    triangles.Add(prev.I);
                    triangles.Add(ear.I);
                    triangles.Add(next.I);

                    RemoveNode(ear);
                    ear = next;
                    stop = next;
                    continue;
                }

                ear = next;

                // if we looped through the whole remaining polygon and can't find any more ears
                if (ear == stop)
                {
                    // try filtering collinear/coincident points and slicing again — repeat as long as
                    // filtering actually removes nodes, since each removal can expose new ears
                    _filteredOut = false;
                    ear = FilterPoints(ear);
                    if (_filteredOut)
                    {
                        stop = ear;
                        continue;
                    }

                    // filtering is exhausted: cure small local self-intersections once, then retry
                    if (!cured)
                    {
                        ear = CureLocalIntersections(ear, triangles);
                        stop = ear;
                        cured = true;
                        continue;
                    }

                    // as a last resort, try splitting the remaining polygon into two
                    SplitEarcut(ear, triangles, minX, minY, invSize);
                    break;
                }
            }
        }

        // check whether a polygon node forms a valid ear with adjacent nodes
        private static bool IsEar(Node ear)
        {
            // reflex check (Area(a, b, c) >= 0) is hoisted into the EarcutLinked caller
            Node a = ear.Prev, b = ear, c = ear.Next;
            double ax = a.X, bx = b.X, cx = c.X, ay = a.Y, by = b.Y, cy = c.Y;
            // triangle bbox
            double x0 = Math.Min(ax, Math.Min(bx, cx));
            double y0 = Math.Min(ay, Math.Min(by, cy));
            double x1 = Math.Max(ax, Math.Max(bx, cx));
            double y1 = Math.Max(ay, Math.Max(by, cy));

            // make sure we don't have other points inside the potential ear
            Node p = c.Next;
            while (p != a)
            {
                if (p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1 && !(ax == p.X && ay == p.Y) &&
                    PointInTriangle(ax, ay, bx, by, cx, cy, p.X, p.Y) && Area(p.Prev, p, p.Next) >= 0) return false;
                p = p.Next;
            }

            return true;
        }

        private static bool IsEarHashed(Node ear, double minX, double minY, double invSize)
        {
            // reflex check is hoisted into the EarcutLinked caller (see IsEar)
            Node a = ear.Prev, b = ear, c = ear.Next;
            double ax = a.X, bx = b.X, cx = c.X, ay = a.Y, by = b.Y, cy = c.Y;
            // triangle bbox
            double x0 = Math.Min(ax, Math.Min(bx, cx));
            double y0 = Math.Min(ay, Math.Min(by, cy));
            double x1 = Math.Max(ax, Math.Max(bx, cx));
            double y1 = Math.Max(ay, Math.Max(by, cy));
            // z-order range for the current triangle bbox;
            int minZ = ZOrder(x0, y0, minX, minY, invSize);
            int maxZ = ZOrder(x1, y1, minX, minY, invSize);

            Node? p = ear.PrevZ;
            while (p != null && p.Z >= minZ)
            {
                // look for points inside the triangle in decreasing z-order
                if (p.X >= x0 && p.X <= x1 && p.Y >= y0 && p.Y <= y1 && p != c && !(ax == p.X && ay == p.Y) &&
                    PointInTriangle(ax, ay, bx, by, cx, cy, p.X, p.Y) && Area(p.Prev, p, p.Next) >= 0) return false;
                p = p.PrevZ;
            }

            Node? n = ear.NextZ;
            while (n != null && n.Z <= maxZ)
            {
                // look for points in increasing z-order
                if (n.X >= x0 && n.X <= x1 && n.Y >= y0 && n.Y <= y1 && n != c && !(ax == n.X && ay == n.Y) &&
                    PointInTriangle(ax, ay, bx, by, cx, cy, n.X, n.Y) && Area(n.Prev, n, n.Next) >= 0) return false;
                n = n.NextZ;
            }

            return true;
        }

        // go through all polygon nodes and cure small local self-intersections
        private Node CureLocalIntersections(Node start, List<int> triangles)
        {
            Node p = start;
            bool cured = false;
            do
            {
                Node a = p.Prev;
                Node b = p.Next.Next;

                if (Intersects(a, p, p.Next, b, false) && LocallyInside(a, b) && LocallyInside(b, a))
                {
                    triangles.Add(a.I);
                    triangles.Add(p.I);
                    triangles.Add(b.I);

                    // remove two nodes involved
                    RemoveNode(p);
                    RemoveNode(p.Next);

                    p = start = b;
                    cured = true;
                }

                p = p.Next;
            } while (p != start);

            return cured ? FilterPoints(p) : p;
        }

        // try splitting polygon into two and triangulate them independently
        private void SplitEarcut(Node start, List<int> triangles, double minX, double minY, double invSize)
        {
            // look for a valid diagonal that divides the polygon into two
            Node a = start;
            do
            {
                Node b = a.Next.Next;
                while (b != a.Prev)
                {
                    if (a.I != b.I && IsValidDiagonal(a, b))
                    {
                        // split the polygon in two by the diagonal
                        Node c = SplitPolygon(a, b);

                        // filter colinear points around the cuts
                        a = FilterPoints(a, a.Next);
                        c = FilterPoints(c, c.Next);

                        // run earcut on each half
                        EarcutLinked(a, triangles, minX, minY, invSize);
                        EarcutLinked(c, triangles, minX, minY, invSize);
                        return;
                    }

                    b = b.Next;
                }

                a = a.Next;
            } while (a != start);
        }

        // link every hole into the outer loop, producing a single-ring polygon without holes
        private Node EliminateHoles(ReadOnlySpan<double> data, ReadOnlySpan<int> holeIndices, Node outerNode, int dim)
        {
            var queue = new List<(Node Node, int Order)>(holeIndices.Length);

            for (int i = 0, len = holeIndices.Length; i < len; i++)
            {
                int start = holeIndices[i] * dim;
                int end = i < len - 1 ? holeIndices[i + 1] * dim : data.Length;
                Node list = LinkedList(data, start, end, dim, false)!;
                if (list == list.Next) _steiners.Add(list);
                queue.Add((GetLeftmost(list), i));
            }

            // List.Sort is unstable; ties keep the input order, as upstream's stable sort does
            queue.Sort(static (a, b) =>
            {
                int result = CompareXYSlope(a.Node, b.Node);
                return result != 0 ? result : a.Order.CompareTo(b.Order);
            });

            // block-bbox index for FindHoleBridge, grown append-only as holes merge (see notes
            // above BuildBlockIndex). Seed it with the outer ring, then append each merged hole.
            BuildBlockIndex(data.Length / dim, holeIndices.Length);
            IndexSegment(outerNode, outerNode);

            // process holes from left to right; _indexActive lets RemoveNode keep block bboxes live as
            // FilterPoints heals edges during merges (see GrowBlock)
            _indexActive = true;
            for (int i = 0; i < queue.Count; i++)
            {
                outerNode = EliminateHole(queue[i].Node, outerNode);
            }

            _indexActive = false;

            // collapse collinear/coincident points across the whole merged ring once before clipping
            return FilterPoints(outerNode);
        }

        private static int CompareXYSlope(Node a, Node b)
        {
            // when the left-most point of 2 holes meet at a vertex, sort the holes counterclockwise so that when we find
            // the bridge to the outer shell is always the point that they meet at.
            int result = a.X.CompareTo(b.X);
            if (result != 0) return result;

            result = a.Y.CompareTo(b.Y);
            if (result != 0) return result;

            // double.CompareTo puts a NaN slope first where JavaScript would read it as a tie,
            // which keeps the comparison a total order
            return Slope(a).CompareTo(Slope(b));

            static double Slope(Node n) => (n.Next.Y - n.Y) / (n.Next.X - n.X);
        }

        // find a bridge between vertices that connects hole with an outer ring and link it
        private Node EliminateHole(Node hole, Node outerNode)
        {
            Node? bridge = FindHoleBridge(hole, outerNode);
            if (bridge == null)
            {
                return outerNode;
            }

            Node bridgeReverse = SplitPolygon(bridge, hole);

            // index the merged-in segment before filtering: in ring order the splice runs
            // bridge -> hole -> bridgeReverse -> bridge2 -> (bridge's old next), covering the
            // hole's edges and both new slit edges. FilterPoints below only drops collinear /
            // coincident points, so these bboxes stay valid (conservative) supersets.
            Node bridge2 = bridgeReverse.Next;
            IndexSegment(bridge, bridge2.Next);

            // heal collinear/coincident points around the two new slit edges
            FilterPoints(bridgeReverse, bridgeReverse.Next);
            return FilterPoints(bridge, bridge.Next);
        }

        // Block-bbox index for FindHoleBridge (issue #183): one [minX,minY,maxX,maxY] bbox per K
        // consecutive ring edges, in a flat array, so the leftward-ray scan can skip whole
        // blocks in O(1) instead of walking the entire merged ring. Grown append-only — the outer
        // ring seeds it, then each merged hole appends a segment (head node, stop node, K-blocks
        // over head..stop); independent segments, not a ring tiling, since splices land mid-ring.
        //
        // FilterPoints only drops collinear/coincident points, so a stale bbox stays a conservative
        // superset of its live edges (never a false skip); the scan skips dead nodes (p.Prev.Next !=
        // p) and lazily advances a dead stop. Blocks are scanned in append (not ring) order, so the
        // chosen bridge can differ from the un-indexed code — a different but equally valid result.
        private void BuildBlockIndex(int maxNodes, int numHoles)
        {
            // upper bound: every input node indexed once, +2 bridge nodes per hole, plus a partial
            // trailing block per appended segment (outer ring + one per hole)
            int maxBlocks = (maxNodes + 2 * numHoles + K - 1) / K + numHoles + 2;
            if (_blockBBox.Length < maxBlocks * 4) _blockBBox = new double[maxBlocks * 4];
            if (_blockHead.Length < maxBlocks)
            {
                _blockHead = new Node[maxBlocks];
                _blockStop = new Node[maxBlocks];
            }

            _numBlocks = 0;
        }

        // index the ring run head..stop (exclusive) as ceil(len / K) blocks; head == stop means
        // the whole ring. each block's bbox covers both endpoints of every edge it owns.
        private void IndexSegment(Node head, Node stop)
        {
            Node p = head;
            do
            {
                int b = _numBlocks++;
                if (b == _blockHead.Length)
                {
                    int capacity = Math.Max(4, b * 2);
                    Array.Resize(ref _blockHead, capacity);
                    Array.Resize(ref _blockStop, capacity);
                    Array.Resize(ref _blockBBox, capacity * 4);
                }

                _blockHead[b] = p;
                double minX = p.X, minY = p.Y, maxX = p.X, maxY = p.Y;
                int k = 0;
                do
                {
                    Node c = p.Next; // edge p->c; bbox must bound both endpoints
                    p.Z = b; // reuse Z as the owning block during EliminateHoles (see GrowBlock)
                    if (c.X < minX) minX = c.X;
                    if (c.X > maxX) maxX = c.X;
                    if (c.Y < minY) minY = c.Y;
                    if (c.Y > maxY) maxY = c.Y;
                    p = c;
