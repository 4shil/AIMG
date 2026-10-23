using System.Buffers;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace Beutl.Graphics.Effects;

// Two-dimensional ARAP with cotangent edge weights and exact positional constraints.
internal sealed class PuppetDeformer
{
    // The iterations stop once no vertex moves further than this in one of them, in the input's units.
    private const float Tolerance = 1f / 64;
    // Bounds the work for a pose that converges slowly, such as one that folds the picture over itself.
    private const int MaxIterations = 100;
    // Amortize the two parallel loop dispatches over enough free vertices.
    private const int ParallelThreshold = 4096;
    private const int ParallelBlockSize = 512;
    // Preserve coupling for edges with nonpositive cotangent sums.
    private const float MinEdgeWeight = 0.25f;
    // Bound the influence of edges opposite very small angles.
    private const float MaxEdgeWeight = 64f;
    private readonly PuppetMesh _mesh;
    private readonly Neighbor[][] _neighbors;
    private readonly int[] _pinAtVertex;
    private readonly int[] _component;
    private readonly int[] _componentPinCount;
    private readonly int[] _pinned;
    private readonly int[] _rotating;
    private readonly int[] _free;
    private readonly LaplacianFactor _laplacian;

    public PuppetDeformer(PuppetMesh mesh) : this(mesh, allowParallel: Environment.ProcessorCount > 1)
    {
    }

    internal PuppetDeformer(PuppetMesh mesh, bool allowParallel)
    {
        _mesh = mesh;
        _neighbors = BuildNeighbors(mesh);
        _component = FindComponents(_neighbors, out int componentCount);
        _componentPinCount = new int[componentCount];
        _pinAtVertex = new int[mesh.Rest.Length];
        Array.Fill(_pinAtVertex, -1);
        for (int pin = 0; pin < mesh.PinVertices.Length; pin++)
        {
            int vertex = mesh.PinVertices[pin];
            if (vertex < 0 || _pinAtVertex[vertex] >= 0) continue;

            _pinAtVertex[vertex] = pin;
            _componentPinCount[_component[vertex]]++;
        }

        _pinned = Enumerable.Range(0, mesh.Rest.Length).Where(vertex => _pinAtVertex[vertex] >= 0).ToArray();
        _rotating = Enumerable.Range(0, mesh.Rest.Length)
            .Where(vertex => _componentPinCount[_component[vertex]] >= 2).ToArray();
        _free = _rotating.Where(vertex => _pinAtVertex[vertex] < 0).ToArray();
        UsesParallelSteps = allowParallel && _free.Length >= ParallelThreshold;
        _laplacian = new LaplacianFactor(_neighbors, _free, _pinAtVertex);
    }

    internal bool UsesParallelSteps { get; }

    public Vector2[] Deform(Size size, Point[] targets) => Deform(size, targets, Tolerance, MaxIterations);

    // Tests solve with a tighter tolerance and more iterations for a converged reference.
    internal Vector2[] Deform(Size size, Point[] targets, float tolerance, int maxIterations)
    {
        Vector2[] rest = _mesh.Rest;
        var displacement = new Vector2[rest.Length];
        bool moved = false;
        foreach (int vertex in _pinned)
        {
            // A pin without a finite destination holds its vertex at rest.
            Vector2 target = PuppetMesh.ToLocal(size, targets[_pinAtVertex[vertex]]);
            if (!float.IsFinite(target.X) || !float.IsFinite(target.Y)) continue;

            Vector2 delta = target - rest[vertex];
            displacement[vertex] = delta;
            moved |= delta != Vector2.Zero;
        }
        if (!moved) return rest;

        // Every solve starts from the pins alone, never from an earlier frame, so it is independent of playback order.
        StartFromRigidFit(rest, displacement);
        if (_free.Length > 0)
            Relax(rest, displacement, tolerance, maxIterations);

        for (int vertex = 0; vertex < rest.Length; vertex++)
            displacement[vertex] += rest[vertex];
        foreach (int vertex in _pinned)
        {
            Vector2 target = PuppetMesh.ToLocal(size, targets[_pinAtVertex[vertex]]);
            if (float.IsFinite(target.X) && float.IsFinite(target.Y))
                displacement[vertex] = target;
        }
        return displacement;
    }

    // Moves each pinned component by the rotation and translation that best map its pins' rest positions onto their
    // destinations, a 2D Procrustes fit, so the local step starts near the rotations the pins ask for. A component with
    // one pin translates exactly, and pins that move rigidly need no further iteration.
    private void StartFromRigidFit(Vector2[] rest, Vector2[] displacement)
    {
        int count = _componentPinCount.Length;
        var restCenters = new Vector2D[count];
        var targetCenters = new Vector2D[count];
        foreach (int vertex in _pinned)
        {
            int component = _component[vertex];
            restCenters[component] += (Vector2D)rest[vertex];
            targetCenters[component] += (Vector2D)rest[vertex] + (Vector2D)displacement[vertex];
        }

        for (int component = 0; component < count; component++)
        {
            if (_componentPinCount[component] == 0) continue;

            restCenters[component] /= _componentPinCount[component];
            targetCenters[component] /= _componentPinCount[component];
        }

        // The best rotation's cosine and sine are in proportion to the sums of the dot and cross products of the pins'
        // rest and target offsets from their centers.
        var rotations = new Vector2D[count];
        foreach (int vertex in _pinned)
        {
            int component = _component[vertex];
            Vector2D from = (Vector2D)rest[vertex] - restCenters[component];
            Vector2D to = (Vector2D)rest[vertex] + (Vector2D)displacement[vertex] - targetCenters[component];
            rotations[component] += new Vector2D(from.X * to.X + from.Y * to.Y, from.X * to.Y - from.Y * to.X);
        }

        for (int component = 0; component < count; component++)
        {
            (double cosine, double sine) = rotations[component];
            double length = Math.Sqrt(cosine * cosine + sine * sine);
            rotations[component] = length > 0 ? rotations[component] / length : new Vector2D(1, 0);
        }

        for (int vertex = 0; vertex < rest.Length; vertex++)
        {
            int component = _component[vertex];
            if (_pinAtVertex[vertex] >= 0 || _componentPinCount[component] == 0) continue;

            (double cosine, double sine) = rotations[component];
            Vector2D offset = (Vector2D)rest[vertex] - restCenters[component];
            Vector2D value = targetCenters[component] - restCenters[component] + new Vector2D(
                (cosine - 1) * offset.X - sine * offset.Y,
                sine * offset.X + (cosine - 1) * offset.Y);
            displacement[vertex] = new Vector2((float)value.X, (float)value.Y);
        }
    }

    // Alternates the local step, which fits each vertex's rotation to its edges, and the global step, which solves the
    // positions for those rotations, until the vertices stop moving.
    private void Relax(Vector2[] rest, Vector2[] displacement, float tolerance, int maxIterations)
    {
        var rotations = new Vector2[rest.Length];
        var right = new Vector2[rest.Length];
        var solved = new Vector2[rest.Length];
        double[]? energyTerms = UsesParallelSteps ? ArrayPool<double>.Shared.Rent(_rotating.Length) : null;
        AndersonMixer? mixer = null;
        try
        {
            double energy = FitRotations(rest, displacement, rotations, energyTerms);
            for (int iteration = 0; iteration < maxIterations; iteration++)
            {
                BuildRight(rest, displacement, rotations, right);
                _laplacian.Solve(right, solved);
                float largest = 0;
                foreach (int vertex in _free)
                    largest = MathF.Max(largest, Vector2.DistanceSquared(solved[vertex], displacement[vertex]));
                // A destination too far away to represent gives a solve that cannot converge.
                if (largest <= tolerance * tolerance || !float.IsFinite(largest))
                {
                    foreach (int vertex in _free)
                        displacement[vertex] = solved[vertex];
                    return;
                }

                mixer ??= new AndersonMixer(_free.Length);
                if (mixer.Mix(_free, displacement, solved))
                {
                    double mixedEnergy = FitRotations(rest, displacement, rotations, energyTerms);
                    if (mixedEnergy < energy)
                    {
                        energy = mixedEnergy;
                        continue;
                    }
                }

                foreach (int vertex in _free)
                    displacement[vertex] = solved[vertex];
                energy = FitRotations(rest, displacement, rotations, energyTerms);
            }
        }
        finally
        {
            mixer?.Dispose();
            if (energyTerms is not null)
                ArrayPool<double>.Shared.Return(energyTerms);
        }
    }

    // The local step: each vertex's rotation that best maps its rest edges onto the current ones. Returns the ARAP energy
    // of the current positions with those rotations.
    private double FitRotations(Vector2[] rest, Vector2[] displacement, Vector2[] rotations, double[]? energyTerms)
    {
        if (energyTerms is not null)
            return FitRotationsParallel(rest, displacement, rotations, energyTerms);

        double energy = 0;
        foreach (int vertex in _rotating)
            energy += FitRotation(rest, displacement, rotations, vertex);
        return energy;
    }

    private double FitRotationsParallel(Vector2[] rest, Vector2[] displacement, Vector2[] rotations, double[] energyTerms)
    {
        Parallel.For(0, (_rotating.Length + ParallelBlockSize - 1) / ParallelBlockSize, block =>
        {
            int start = block * ParallelBlockSize;
            int end = Math.Min(start + ParallelBlockSize, _rotating.Length);
            for (int i = start; i < end; i++)
                energyTerms[i] = FitRotation(rest, displacement, rotations, _rotating[i]);
        });

        // The sum must round in vertex order because it decides whether to keep the accelerated step.
        double energy = 0;
        for (int i = 0; i < _rotating.Length; i++)
            energy += energyTerms[i];
        return energy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private double FitRotation(Vector2[] rest, Vector2[] displacement, Vector2[] rotations, int vertex)
    {
        Vector2 restVertex = rest[vertex];
        Vector2 displacementVertex = displacement[vertex];
        double cosine = 0;
        double sine = 0;
        double squares = 0;
        foreach (var (other, weight) in _neighbors[vertex])
        {
            Vector2 original = restVertex - rest[other];
            Vector2 current = original + displacementVertex - displacement[other];
            cosine += weight * ((double)original.X * current.X + (double)original.Y * current.Y);
            sine += weight * ((double)original.X * current.Y - (double)original.Y * current.X);
            // Squared in double: the energies compared to accept an accelerated step can differ by less than a float
            // squared length rounds away.
            squares += weight * ((double)original.X * original.X + (double)original.Y * original.Y
                + (double)current.X * current.X + (double)current.Y * current.Y);
        }

        double length = Math.Sqrt(cosine * cosine + sine * sine);
        rotations[vertex] = length > 0
            ? new Vector2((float)(cosine / length), (float)(sine / length))
            : Vector2.UnitX;
        return squares - 2 * length;
    }

    private void BuildRight(Vector2[] rest, Vector2[] displacement, Vector2[] rotations, Vector2[] right)
    {
        if (UsesParallelSteps)
            BuildRightParallel(rest, displacement, rotations, right);
        else
            BuildRightRange(rest, displacement, rotations, right, 0, _free.Length);
    }

    private void BuildRightParallel(Vector2[] rest, Vector2[] displacement, Vector2[] rotations, Vector2[] right)
    {
        Parallel.For(0, (_free.Length + ParallelBlockSize - 1) / ParallelBlockSize, block =>
        {
            int start = block * ParallelBlockSize;
            int end = Math.Min(start + ParallelBlockSize, _free.Length);
            BuildRightRange(rest, displacement, rotations, right, start, end);
        });
    }

    private void BuildRightRange(Vector2[] rest, Vector2[] displacement, Vector2[] rotations, Vector2[] right, int start, int end)
    {
        // Solve for displacements from rest so small moves on a large image retain their precision.
        foreach (int vertex in _free.AsSpan(start, end - start))
        {
            Vector2 restVertex = rest[vertex];
            Vector2 rotationVertex = rotations[vertex];
            Vector2 value = Vector2.Zero;
            foreach (var (other, weight) in _neighbors[vertex])
            {
                Vector2 edge = restVertex - rest[other];
                Vector2 rotation = (rotationVertex + rotations[other]) * 0.5f;
                value += weight * (new Vector2(rotation.X * edge.X - rotation.Y * edge.Y,
                    rotation.Y * edge.X + rotation.X * edge.Y) - edge);
                if (_pinAtVertex[other] >= 0)
                    value += weight * displacement[other];
            }
            right[vertex] = value;
        }
    }

    // Anderson acceleration of the local-global iteration (Peng et al., "Anderson Acceleration for Geometry Optimization
    // and Physics Simulation", 2018). Where plain iterations creep along a slow bend, it extrapolates from the last few
    // of them. The caller keeps an extrapolated step only when it lowers the energy.
    private sealed class AndersonMixer : IDisposable
    {
        private const int Depth = 5;
        private readonly int _length;
