using System.Collections.Immutable;
using System.Numerics;
using Beutl.Graphics3D.Gizmo;
using Silk.NET.Assimp;
using AssimpAnimation = Silk.NET.Assimp.Animation;

namespace Beutl.Graphics3D.Models;

public partial class ModelSource
{
    private const double DefaultTicksPerSecond = 25;
    private const double MinimumKeyDistance = 1.0 / 240.0;
    // Relative to the size of the model and to the scale of the node.
    private const float PositionTolerance = 0.0005f;
    private const float ScaleTolerance = 0.001f;
    private const float RotationToleranceDegrees = 0.1f;

    private readonly record struct NodeTransform(Vector3 Scale, Quaternion Rotation, Vector3 Translation);

    private readonly record struct ChainNode(string RawName, NodeTransform Rest);

    /// <param name="Chain">The node and the FBX pivots above it, from the node outwards.</param>
    private sealed record NodeSourceInfo(
        ModelNode Node,
        ImmutableArray<ChainNode> Chain,
        bool ParentMirrored,
        bool Mirrored,
        bool IsRoot,
        bool HasMeshBelow,
        ImmutableArray<NodeSourceInfo> Children);

    private sealed record AnimationChannel(
        (double Time, Vector3 Value)[] Position,
        (double Time, Quaternion Value)[] Rotation,
        (double Time, Vector3 Value)[] Scale);

    private static NodeTransform DecomposeRest(Matrix4x4 matrix)
    {
        Matrix4x4.Decompose(matrix, out Vector3 scale, out Quaternion rotation, out Vector3 translation);
        return new NodeTransform(scale, rotation, translation);
    }

    private static unsafe IReadOnlyList<string?>? ReadAnimationNames(Scene* scene)
    {
        if (scene->MNumAnimations == 0)
            return null;

        var names = new string?[scene->MNumAnimations];
        for (int i = 0; i < names.Length; i++)
        {
            string name = scene->MAnimations[i]->MName.AsString;
            names[i] = string.IsNullOrWhiteSpace(name) ? null : name;
        }

        return names;
    }

    private unsafe ModelNode ReadNodeAnimations(Assimp assimp, Scene* scene, NodeSourceInfo root)
    {
        if (scene->MNumAnimations == 0)
            return root.Node;

        // Only what moves a mesh is read, so that the joints of a skeleton cost nothing.
        var names = new HashSet<string>(StringComparer.Ordinal);
        CollectAnimatableNames(root, names);
        // A channel knows its node only by the name, so it could belong to any node with that name.
        names.ExceptWith(GetNames(root).GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1).Select(group => group.Key).ToArray());

        // .NET loads version 6 of the library on Windows and version 5 elsewhere, whose rotation keys lack the
        // interpolation that the binding declares.
        int rotationKeySize = assimp.GetVersionMajor() >= 6 ? sizeof(QuatKey) : sizeof(double) + sizeof(Quaternion);
        var animations = new Dictionary<string, AnimationChannel>[scene->MNumAnimations];
        for (int i = 0; i < animations.Length; i++)
        {
            AssimpAnimation* animation = scene->MAnimations[i];
            double ticksPerSecond = animation->MTicksPerSecond > 0 ? animation->MTicksPerSecond : DefaultTicksPerSecond;
            animations[i] = new Dictionary<string, AnimationChannel>(StringComparer.Ordinal);
            for (uint j = 0; j < animation->MNumChannels; j++)
            {
                NodeAnim* channel = animation->MChannels[j];
                string name = channel->MNodeName.AsString;
                if (names.Contains(name))
                    animations[i].TryAdd(name, ReadChannel(channel, ticksPerSecond, rotationKeySize));
            }
        }

        (Vector3 Min, Vector3 Max)[] bounds = [.. GetMeshBounds()];
        float modelSize = bounds.Length == 0 ? 0f : Vector3.Distance(
            bounds.Select(mesh => mesh.Min).Aggregate(Vector3.Min),
            bounds.Select(mesh => mesh.Max).Aggregate(Vector3.Max));
        return AttachAnimations(root, animations, modelSize, Quaternion.CreateFromRotationMatrix(_toYUp));
    }

    private static IEnumerable<string> GetNames(NodeSourceInfo info)
        => info.Chain.Select(node => node.RawName).Concat(info.Children.SelectMany(GetNames));

    private static void CollectAnimatableNames(NodeSourceInfo info, HashSet<string> names)
    {
        if (!info.HasMeshBelow) return;

        foreach (ChainNode node in info.Chain)
            names.Add(node.RawName);
        foreach (NodeSourceInfo child in info.Children)
            CollectAnimatableNames(child, names);
    }

    private static unsafe AnimationChannel ReadChannel(NodeAnim* channel, double ticksPerSecond, int rotationKeySize)
    {
        // A broken file can hold times and values that are not finite, which no key frame could follow.
        var rotation = new List<(double Time, Quaternion Value)>();
        for (uint i = 0; i < channel->MNumRotationKeys; i++)
        {
            var key = (QuatKey*)((byte*)channel->MRotationKeys + (i * (nuint)rotationKeySize));
            AssimpQuaternion* value = &key->MValue;
            var quaternion = new Quaternion(value->X, value->Y, value->Z, value->W);
            double time = key->MTime / ticksPerSecond;
            if (double.IsFinite(time) && float.IsFinite(quaternion.LengthSquared()) && quaternion.LengthSquared() > 0)
                rotation.Add((time, Quaternion.Normalize(quaternion)));
