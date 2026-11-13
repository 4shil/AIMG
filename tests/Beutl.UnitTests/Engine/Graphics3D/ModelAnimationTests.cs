using System.Collections.Immutable;
using System.Numerics;
using System.Text.Json.Nodes;
using Beutl;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Engine;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using NUnit.Framework;

namespace Beutl.UnitTests.Engine.Graphics3D;

public sealed class ModelAnimationTests
{
    private const long KTimePerSecond = 46186158000L;
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-animation-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    [Test]
    public void Gltf_translation_rotation_and_scale_tracks_start_at_file_key_times_and_round_a_quarter_turn()
    {
        string path = Path.Combine(_root, "basic.gltf");
        var nodes = new[]
        {
            Node("Base", children: [1], translation: [2, 3, 4]),
            Node("Spinner", mesh: 0, translation: [0, 1, 0]),
        };
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            nodes,
            [0],
            [
                new GltfAnimation("Move",
                [
                    VectorChannel(0, "translation", [0.5f, 1.5f], [2, 3, 4, 4, 5, 6]),
                    RotationChannel(1, [0.5f, 1.5f],
                    [
                        Quaternion.Identity,
                        Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2),
                    ]),
                    VectorChannel(1, "scale", [0.5f, 1.5f], [1, 1, 1, 2, 3, 4]),
                ]),
            ]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        ModelNode root = source.RootNode!;
        ModelNode spinner = root.Children.Single();

        Assert.Multiple(() =>
        {
            Assert.That(source.AnimationNames, Is.EqualTo(new[] { "Move" }));
            Assert.That(root.Animations, Has.Length.EqualTo(1));
            Assert.That(spinner.Animations, Has.Length.EqualTo(1));
        });

        ModelNodeAnimation rootAnimation = root.Animations[0]!;
        ModelNodeAnimation spinnerAnimation = spinner.Animations[0]!;
        AssertTimes(rootAnimation.Position, 0.5, 1.5);
        AssertTimes(spinnerAnimation.Rotation, 0.5, 1.5);
        AssertTimes(spinnerAnimation.Scale, 0.5, 1.5);
        Assert.Multiple(() =>
        {
            Assert.That(rootAnimation.Position.Select(key => key.Value), Is.EqualTo(new[]
            {
                new Vector3(2, -3, -4),
                new Vector3(4, -5, -6),
            }));
            Assert.That(rootAnimation.Rotation, Is.Empty);
            Assert.That(rootAnimation.Scale, Is.Empty);
            Assert.That(spinnerAnimation.Position, Is.Empty);
            Assert.That(spinnerAnimation.Rotation.Select(key => key.Value), Is.EqualTo(new[]
            {
                Vector3.Zero,
                new Vector3(90, 0, 0),
            }));
            Assert.That(spinnerAnimation.Scale.Select(key => key.Value), Is.EqualTo(new[]
            {
                Vector3.One,
                new Vector3(2, 3, 4),
            }));
        });
    }

    [TestCase("X")]
    [TestCase("Y")]
    [TestCase("Z")]
    public void Rotation_tracks_keep_turning_for_five_turns_about_each_single_axis(string axis)
    {
        Vector3 axisVector = axis switch
        {
            "X" => Vector3.UnitX,
            "Y" => Vector3.UnitY,
            _ => Vector3.UnitZ,
        };
        int component = axis switch
        {
            "X" => 0,
            "Y" => 1,
            _ => 2,
        };
        float sign = axis == "X" ? 1f : -1f;
        int keyCount = 21;
        float[] times = [.. Enumerable.Range(0, keyCount).Select(i => i * 0.1f)];
        Quaternion[] rotations = [.. Enumerable.Range(0, keyCount).Select(i =>
            Quaternion.CreateFromAxisAngle(axisVector, i * MathF.PI / 2))];
        string path = Path.Combine(_root, $"wheel-{axis}.gltf");
        WriteGltf(path,
            [MeshDef("WheelMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Wheel", mesh: 0)],
            [0],
            [new GltfAnimation("Spin", [RotationChannel(0, times, rotations)])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        ModelNodeAnimation animation = source.RootNode!.Animations[0]!;
        ImmutableArray<ModelAnimationKey> track = animation.Rotation;
        TestContext.WriteLine($"Wheel {axis}: {track.Length} key frames for {keyCount} file keys");
        Assert.That(track, Is.Not.Empty);
        float[] angles = [.. track.Select(key => key.Value[component])];
        Assert.That(track.Length, Is.LessThanOrEqualTo(keyCount));
        float first = angles[0];
        float last = angles[^1];
        Assert.That(MathF.Abs(first), Is.LessThan(0.01f));
        Assert.That(last, Is.EqualTo(sign * 1800f).Within(0.5f));
        for (int i = 1; i < angles.Length; i++)
        {
            Assert.That(sign * angles[i], Is.GreaterThan(sign * angles[i - 1]), $"angle {i} must keep growing: {string.Join(", ", angles)}");
        }
    }

    [TestCase("arbitrary")]
    [TestCase("pitch")]
    public void Rotation_tracks_follow_slerp_within_limit_for_arbitrary_and_gimbal_orientations(string kind)
    {
        Quaternion beutlStart;
        Quaternion beutlEnd;
        if (kind == "arbitrary")
        {
            beutlStart = Quaternion.CreateFromYawPitchRoll(Degrees(25), Degrees(-15), Degrees(40));
            Vector3 axis = Vector3.Normalize(new Vector3(1, 2, 3));
            beutlEnd = Quaternion.Normalize(Quaternion.Concatenate(
                beutlStart, Quaternion.CreateFromAxisAngle(axis, Degrees(150))));
        }
        else
        {
            beutlStart = Quaternion.CreateFromYawPitchRoll(Degrees(30), Degrees(80), Degrees(20));
            beutlEnd = Quaternion.CreateFromYawPitchRoll(Degrees(30), Degrees(100), Degrees(20));
        }

        Quaternion fileStart = ConjugateToBeutl(beutlStart);
        Quaternion fileEnd = ConjugateToBeutl(beutlEnd);
        string path = Path.Combine(_root, $"rotation-{kind}.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Turn", [RotationChannel(0, [0f, 1f], [fileStart, fileEnd])])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        ImmutableArray<ModelAnimationKey> track = source.RootNode!.Animations[0]!.Rotation;
        Assert.That(track, Is.Not.Empty);
        float maxError = 0f;
        for (int i = 0; i < 200; i++)
        {
            double t = i / 199.0;
            Quaternion actual = EvaluateRotationTrack(track, t);
            Quaternion expected = IndependentSlerp(beutlStart, beutlEnd, (float)t);
            maxError = MathF.Max(maxError, AngleDegrees(actual, expected));
        }

        TestContext.WriteLine($"Rotation {kind}: max error {maxError} degrees, {track.Length} keys");
        Assert.That(maxError, Is.LessThanOrEqualTo(0.15f));
    }

    [TestCase("nested")]
    [TestCase("mirror")]
    [TestCase("fbx")]
    public void Rest_transform_of_animated_nodes_matches_imported_transform(string kind)
    {
        string path = kind == "fbx" ? WriteAnimatedPivotFbxPath() : WriteRestAnimatedGltf(kind);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        ModelNode root = source.RootNode!;
        bool checkedAny = false;
        Visit(root);

        void Visit(ModelNode node)
        {
            if (node.Animations is { Length: > 0 } && node.Animations[0] is { } animation)
            {
                checkedAny = true;
                Assert.Multiple(() =>
                {
                    if (!animation.Position.IsEmpty)
                    {
                        ModelAnimationKey key = animation.Position.Single(k => Math.Abs(k.Time) < 1e-5);
                        Assert.That(Vector3.Distance(key.Value, node.Position), Is.LessThan(1e-3f),
                            $"{node.Name} position {key.Value} != {node.Position}");
                    }

                    if (!animation.Rotation.IsEmpty)
                    {
                        ModelAnimationKey key = animation.Rotation.Single(k => Math.Abs(k.Time) < 1e-5);
                        Assert.That(AngleDegrees(EulerToQuaternion(node.Rotation), EulerToQuaternion(key.Value)),
                            Is.LessThan(0.01f), $"{node.Name} rotation {key.Value} != {node.Rotation}");
                    }

                    if (!animation.Scale.IsEmpty)
                    {
                        ModelAnimationKey key = animation.Scale.Single(k => Math.Abs(k.Time) < 1e-5);
                        Assert.That(Vector3.Distance(key.Value, node.Scale), Is.LessThan(1e-3f),
                            $"{node.Name} scale {key.Value} != {node.Scale}");
                    }
                });
            }

            foreach (ModelNode child in node.Children)
                Visit(child);
        }

        Assert.That(checkedAny, Is.True);
    }

    [TestCase("gltf")]
    [TestCase("fbx")]
    public void Animated_objects_match_world_vertices_computed_from_file_matrices(string kind)
    {
        string path;
        Model3D model;
        Func<int, double, Vector3[]>? expectedFromSource = null;
        if (kind == "gltf")
        {
            path = WriteMainGltf(out Func<int, double, Vector3[]> expected);
            expectedFromSource = expected;
        }
        else
        {
            path = WriteAnimatedPivotFbxPath();
        }

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        model = new Model3D { Source = { Value = source } };
        model.Scale.Value = Vector3.One;
        Assert.That(model.AnimatableAnimationIndices(), Does.Contain(0));
        Assert.That(model.CanApplyAnimation(), Is.True);
        model.ApplyAnimation(0);

        Func<int, double, Vector3[]> expectedAtTime = (meshIndex, time) =>
        {
            if (kind == "gltf")
                return expectedFromSource!(meshIndex, time);
            return ExpectedFbxMeshVertices(meshIndex, time);
        };

        float modelSize = ModelSize(source);
        float limit = 0.001f * modelSize;
        for (int sample = 0; sample < 50; sample++)
        {
            double t = sample * 2.0 / 49.0;
            Dictionary<int, Vector3[]> actual = ActualWorldVertices(model, MediaTime.FromSeconds(t));
            Assert.That(actual.Count, Is.EqualTo(source.MeshCount));
            for (int meshIndex = 0; meshIndex < source.MeshCount; meshIndex++)
            {
                Vector3[] expected = expectedAtTime(meshIndex, t);
                Vector3[] actualMesh = actual[meshIndex];
                Assert.That(actualMesh, Has.Length.EqualTo(expected.Length));
                for (int v = 0; v < expected.Length; v++)
                {
                    float error = Vector3.Distance(actualMesh[v], expected[v]);
                    Assert.That(error, Is.LessThan(limit),
                        $"{kind} time {t:F3} mesh {meshIndex} vertex {v}: {actualMesh[v]} != {expected[v]} (limit {limit})");
                }
            }
        }
    }

    [Test]
    public void Scale_animation_can_pass_through_zero_and_back()
    {
        string path = Path.Combine(_root, "scale-zero.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Pulse",
            [
                VectorChannel(0, "scale", [0f, 1f, 2f], [1, 1, 1, 0, 0, 0, 1, 1, 1]),
            ])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        ModelNodeAnimation animation = source.RootNode!.Animations[0]!;
        ImmutableArray<ModelAnimationKey> track = animation.Scale;
        AssertTimes(track, 0, 1, 2);
        Assert.Multiple(() =>
        {
            Assert.That(track.Select(key => key.Value), Is.EqualTo(new[]
            {
                Vector3.One,
                Vector3.Zero,
                Vector3.One,
            }));
        });
    }

    [Test]
    public void Scale_that_is_zero_at_rest_still_imports_without_breaking_animation_reading()
    {
        string path = Path.Combine(_root, "scale-zero-rest.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0, scale: [0, 1, 1])],
            [0],
            [new GltfAnimation("Move",
            [
                VectorChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
            ])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.Multiple(() =>
        {
            Assert.That(source.HasNodeTree, Is.False);
            Assert.That(model.AnimatableAnimationIndices(), Is.Empty);
            Assert.That(model.CanApplyAnimation(), Is.False);
            Assert.That(model.Children.Single(), Is.TypeOf<MeshObject3D>());
            Assert.That(((ModelMesh)((MeshObject3D)model.Children.Single()).Mesh.Value!).IsLocal, Is.False);
        });
        model.ApplyAnimation(0);
    }

    [Test]
    public void Baked_animation_is_reduced_and_stays_within_limits()
    {
        const int frames = 250;
        const float duration = 4f;
        float[] times = [.. Enumerable.Range(0, frames).Select(i => i * duration / (frames - 1))];
        float[] positions = new float[frames * 3];
        float[] rotations = new float[frames * 4];
        float[] scales = new float[frames * 3];
        for (int i = 0; i < frames; i++)
        {
            float u = times[i] / duration;
            positions[i * 3] = 10f * u * u;
            positions[i * 3 + 1] = 2f * MathF.Sin(u * MathF.PI);
            positions[i * 3 + 2] = -3f * u;
            Quaternion q = Quaternion.Normalize(Quaternion.CreateFromYawPitchRoll(
                Degrees(140f * u), Degrees(60f * MathF.Sin(u * MathF.PI)), Degrees(45f * u * u)));
            rotations[i * 4] = q.X;
            rotations[i * 4 + 1] = q.Y;
            rotations[i * 4 + 2] = q.Z;
            rotations[i * 4 + 3] = q.W;
            float s = 1f + 0.5f * u * u;
            scales[i * 3] = s;
            scales[i * 3 + 1] = s;
            scales[i * 3 + 2] = s;
        }

        string path = Path.Combine(_root, "baked.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 20, 0, 0, 0, 20, 20]))],
            [Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Baked",
            [
                new GltfChannel(0, "translation", times, positions),
                new GltfChannel(0, "rotation", times, rotations),
                new GltfChannel(0, "scale", times, scales),
            ])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        ModelNodeAnimation animation = source.RootNode!.Animations[0]!;
        TestContext.WriteLine(
            $"Baked keys: position={animation.Position.Length} rotation={animation.Rotation.Length} scale={animation.Scale.Length}");
        Assert.Multiple(() =>
        {
            Assert.That(animation.Position.Length, Is.GreaterThan(1));
            Assert.That(animation.Rotation.Length, Is.GreaterThan(1));
            Assert.That(animation.Scale.Length, Is.GreaterThan(1));
            Assert.That(animation.Position.Length, Is.LessThanOrEqualTo(40));
            Assert.That(animation.Rotation.Length, Is.LessThanOrEqualTo(40));
            Assert.That(animation.Scale.Length, Is.LessThanOrEqualTo(40));
        });

        float modelSize = ModelSize(source);
        float positionLimit = 0.0005f * modelSize;
        float scaleLimit = 0.001f * 1f;
        for (int i = 0; i < 100; i++)
        {
            double t = i * duration / 99.0;
            Vector3 expectedPosition = IndependentVectorSample(times, positions, 3, t);
            expectedPosition = new Vector3(expectedPosition.X, -expectedPosition.Y, -expectedPosition.Z);
            Vector3 expectedScale = IndependentVectorSample(times, scales, 3, t);
            Quaternion expectedRotation = ConjugateToBeutl(IndependentQuaternionSample(times, rotations, t));
            Vector3 actualPosition = EvaluateVectorTrack(animation.Position, t);
            Vector3 actualScale = EvaluateVectorTrack(animation.Scale, t);
            Quaternion actualRotation = EvaluateRotationTrack(animation.Rotation, t);
            Assert.Multiple(() =>
            {
                Assert.That(Vector3.Distance(actualPosition, expectedPosition), Is.LessThanOrEqualTo(positionLimit),
                    $"position at {t}");
                Assert.That(Vector3.Distance(actualScale, expectedScale), Is.LessThanOrEqualTo(scaleLimit),
                    $"scale at {t}");
                Assert.That(AngleDegrees(actualRotation, expectedRotation), Is.LessThanOrEqualTo(0.1f),
                    $"rotation at {t}");
            });
        }
    }

    [Test]
    public void Position_tolerance_counts_the_scale_of_the_parents()
    {
        const int frames = 120;
        float[] times = [.. Enumerable.Range(0, frames).Select(i => i / 60f)];
        Vector3[] positions =
        [
            .. Enumerable.Range(0, frames).Select(i => new Vector3(
                0.05f * MathF.Cos(i * MathF.Tau / frames), 0.05f * MathF.Sin(i * MathF.Tau / frames), 0)),
        ];
        string path = Path.Combine(_root, "scaled-parent.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 0.01f, 0, 0, 0, 0.01f, 0]))],
            [Node("Parent", children: [1], scale: [100, 100, 100]), Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Circle", [VectorChannel(1, "translation", times, positions)])]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        ImmutableArray<ModelAnimationKey> track = source.RootNode!.Children.Single().Animations[0]!.Position;

        for (int i = 0; i < frames; i++)
        {
            var expected = new Vector3(positions[i].X, -positions[i].Y, 0);
            float error = 100 * Vector3.Distance(EvaluateVectorTrack(track, times[i]), expected);
            Assert.That(error, Is.LessThan(0.001f * ModelSize(source)), $"frame {i}");
        }
    }

    [Test]
    public void Small_scale_is_animated_beside_a_large_one()
    {
        string path = Path.Combine(_root, "small-scale.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Large", mesh: 0, scale: [100, 100, 100]), Node("Small", mesh: 0, scale: [0.01f, 0.01f, 0.01f])],
            [0, 1],
            [new GltfAnimation("Grow", [VectorChannel(1, "scale", [0f, 1f], [0.01f, 0.01f, 0.01f, 0.02f, 0.02f, 0.02f])])]);
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));

        ModelNodeAnimation? animation = source.RootNode!.Children.Single(node => node.Name == "Small").Animations[0];
        Assert.That(animation?.Scale.Select(key => key.Value),
            Is.EqualTo(new[] { new Vector3(0.01f), new Vector3(0.02f) }));
    }

    [Test]
    public void An_animation_that_starts_mirrored_stays_mirrored()
    {
        string path = Path.Combine(_root, "flip.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Flip", [VectorChannel(0, "scale", [0f, 1f], [-1, 1, 1, 1, 1, 1])])]);
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));

        ModelNodeAnimation animation = source.RootNode!.Animations[0]!;
        Assert.That(animation.Scale.Select(key => key.Value), Is.EqualTo(new[] { new Vector3(-1, 1, 1), Vector3.One }));
        Assert.That(animation.Rotation, Is.Empty);
    }

    [Test]
    public void Other_angles_for_the_same_orientation_near_the_pole_can_be_imported()
    {
        // Near a pitch of 90 degrees very different angles give almost the same orientation, so nothing moves visibly.
        // Whether the first and the last angles come out exactly equal depends on the rounding.
        const int count = 60;
        string path = Path.Combine(_root, "pole.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [.. Enumerable.Range(0, count).Select(i => Node($"Part {i}", mesh: 0))],
            [.. Enumerable.Range(0, count)],
            [new GltfAnimation("Turn", [.. Enumerable.Range(0, count).Select(i => RotationChannel(i,
                [0f, 0.001f, 0.002f],
                [ConjugateToBeutl(Near(i, 0)), ConjugateToBeutl(Near(i, 30)), ConjugateToBeutl(Near(i, 0))]))])]);
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));

        for (int i = 0; i < count; i++)
        {
            ImmutableArray<ModelAnimationKey> track = source.RootNode!.Children[i].Animations[0]!.Rotation;
            Assert.That(AngleDegrees(EvaluateRotationTrack(track, 0.001), Near(i, 30)), Is.LessThan(0.15f));
        }

        static Quaternion Near(int i, float offset)
            => Quaternion.CreateFromYawPitchRoll(Degrees((i * 3) + offset), Degrees(89.97f), Degrees(40 + offset));
    }

    [Test]
    public void Keys_that_are_not_finite_are_left_out()
    {
        string path = Path.Combine(_root, "broken.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Broken", [VectorChannel(0, "translation", [0f, 1f, 12345f], [0, 0, 0, 1, 0, 0, 2, 0, 0])])]);
        JsonNode json = JsonNode.Parse(File.ReadAllText(path))!;
        string[] uri = json["buffers"]![0]!["uri"]!.GetValue<string>().Split(',');
        byte[] buffer = Convert.FromBase64String(uri[1]);
        int index = buffer.AsSpan().IndexOf(BitConverter.GetBytes(12345f));
        BitConverter.GetBytes(float.PositiveInfinity).CopyTo(buffer, index);
        json["buffers"]![0]!["uri"] = $"{uri[0]},{Convert.ToBase64String(buffer)}";
        File.WriteAllText(path, json.ToJsonString());
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));

        AssertTimes(source.RootNode!.Animations[0]!.Position, 0, 1);
    }

    [Test]
    public void Constant_animations_are_dropped_at_rest_and_kept_as_one_key_otherwise()
    {
        const int frames = 250;
        const float duration = 4f;
        float[] times = [.. Enumerable.Range(0, frames).Select(i => i * duration / (frames - 1))];

        string restPath = Path.Combine(_root, "constant-rest.gltf");
        WriteGltf(restPath,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0, translation: [1, 2, 3])],
            [0],
            [new GltfAnimation("Stay",
            [
                new GltfChannel(0, "translation", times, Repeat(1, 2, 3, frames)),
                new GltfChannel(0, "rotation", times, RepeatQuaternion(Quaternion.Identity, frames)),
                new GltfChannel(0, "scale", times, Repeat(1, 1, 1, frames)),
            ])]);

        var restSource = new ModelSource();
        restSource.ReadFrom(new Uri(restPath));
        var restModel = new Model3D { Source = { Value = restSource } };
        Assert.Multiple(() =>
        {
            Assert.That(restSource.RootNode!.Animations[0], Is.Null);
            Assert.That(restModel.AnimatableAnimationIndices(), Is.Empty);
        });

        string offsetPath = Path.Combine(_root, "constant-offset.gltf");
        WriteGltf(offsetPath,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0, translation: [1, 2, 3])],
            [0],
            [new GltfAnimation("Hold",
            [
                new GltfChannel(0, "translation", times, Repeat(4, 2, 3, frames)),
                new GltfChannel(0, "rotation", times, RepeatQuaternion(Quaternion.Identity, frames)),
                new GltfChannel(0, "scale", times, Repeat(1, 1, 1, frames)),
            ])]);

        var offsetSource = new ModelSource();
        offsetSource.ReadFrom(new Uri(offsetPath));
        ModelNodeAnimation offsetAnimation = offsetSource.RootNode!.Animations[0]!;
        Assert.Multiple(() =>
        {
            Assert.That(offsetAnimation.Rotation, Is.Empty);
            Assert.That(offsetAnimation.Scale, Is.Empty);
            Assert.That(offsetAnimation.Position, Has.Length.EqualTo(1));
            Assert.That(offsetAnimation.Position[0].Time, Is.EqualTo(0).Within(1e-5));
            Assert.That(offsetAnimation.Position[0].Value, Is.EqualTo(new Vector3(4, -2, -3)));
        });
    }

    [Test]
    public void Applying_rotation_only_animation_leaves_a_user_moved_part_in_place()
    {
        string path = Path.Combine(_root, "rotate-only.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Turn",
            [
                RotationChannel(0, [0f, 1f],
                [
                    Quaternion.Identity,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2),
                ]),
            ])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Scale.Value = Vector3.One;
        var part = (MeshObject3D)model.Children.Single();
        part.Position.Value = new Vector3(7, 8, 9);
        model.ApplyAnimation(0);

        Assert.Multiple(() =>
        {
            Assert.That(part.Position.Value, Is.EqualTo(new Vector3(7, 8, 9)));
            Assert.That(part.Position.GetKeyFrameAnimation(), Is.Null);
            Assert.That(part.Rotation.GetKeyFrameAnimation(), Is.Not.Null);
            Assert.That(part.Position.Evaluate(new CompositionContext(MediaTime.FromSeconds(0.5))),
                Is.EqualTo(new Vector3(7, 8, 9)));
        });
    }

    [Test]
    public void Applying_second_animation_replaces_the_first_and_restores_untouched_values()
    {
        string path = Path.Combine(_root, "two-animations.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0, translation: [1, 2, 3])],
            [0],
            [
                new GltfAnimation("First",
                [
                    VectorChannel(0, "translation", [0f, 1f], [1, 2, 3, 3, 2, 3]),
                ]),
                new GltfAnimation("Second",
                [
                    RotationChannel(0, [0f, 1f],
                    [
                        Quaternion.Identity,
                        Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2),
                    ]),
                ]),
            ]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Scale.Value = Vector3.One;
        var part = (MeshObject3D)model.Children.Single();
        Assert.That(model.AnimatableAnimationIndices(), Is.EqualTo(new[] { 0, 1 }));

        model.ApplyAnimation(0);
        Assert.That(part.Position.GetKeyFrameAnimation(), Is.Not.Null);
        Assert.That(part.Rotation.GetKeyFrameAnimation(), Is.Null);

        model.ApplyAnimation(1);
        var context = new CompositionContext(MediaTime.FromSeconds(1));
        Assert.Multiple(() =>
        {
            Assert.That(part.Position.GetKeyFrameAnimation(), Is.Null);
            Assert.That(part.Rotation.GetKeyFrameAnimation(), Is.Not.Null);
            Assert.That(part.Position.Value, Is.EqualTo(new Vector3(1, -2, -3)));
            Assert.That(part.Position.Evaluate(context), Is.EqualTo(new Vector3(1, -2, -3)));
            Assert.That(AngleDegrees(
                Quaternion.CreateFromYawPitchRoll(
                    Degrees(part.Rotation.Evaluate(context).Y),
                    Degrees(part.Rotation.Evaluate(context).X),
                    Degrees(part.Rotation.Evaluate(context).Z)),
                Quaternion.CreateFromAxisAngle(Vector3.UnitZ, -MathF.PI / 2)), Is.LessThan(0.01f));
        });
    }

    [Test]
    public void Applying_an_animation_keeps_key_frames_that_no_other_animation_made()
    {
        string path = Path.Combine(_root, "own-keys.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [
                new GltfAnimation("Move", [VectorChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0])]),
                new GltfAnimation("Grow", [VectorChannel(0, "scale", [0f, 1f], [1, 1, 1, 2, 2, 2])]),
            ]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        var part = (MeshObject3D)model.Children.Single();
        var own = new KeyFrameAnimation<Vector3>();
        own.KeyFrames.Add(new KeyFrame<Vector3> { Value = { Value = new Vector3(5, 0, 0) } });
        part.Position.SetKeyFrameAnimation(own);

        model.ApplyAnimation(1);

        Assert.That(part.Position.GetKeyFrameAnimation(), Is.SameAs(own));
        Assert.That(part.Scale.GetKeyFrameAnimation(), Is.Not.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Applying_another_animation_keeps_key_frames_with_a_changed_easing_or_clock(bool easing)
    {
        string path = Path.Combine(_root, "changed-keys.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [
                new GltfAnimation("Move", [VectorChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0])]),
                new GltfAnimation("Grow", [VectorChannel(0, "scale", [0f, 1f], [1, 1, 1, 2, 2, 2])]),
            ]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        var part = (MeshObject3D)model.Children.Single();
        model.ApplyAnimation(0);
        KeyFrameAnimation<Vector3> changed = part.Position.GetKeyFrameAnimation()!;
        if (easing)
            ((KeyFrame)changed.KeyFrames[1]).Easing.Value = new SineEaseInOut();
        else
            changed.UseGlobalClock.Value = true;

        model.ApplyAnimation(1);

        Assert.That(part.Position.GetKeyFrameAnimation(), Is.SameAs(changed));
    }

    [Test]
    public void Unnamed_identity_node_is_kept_only_when_an_animation_moves_it()
    {
        NodeSpec[] nodes =
        [
            Node(null, children: [1]),
            Node("Part", mesh: 0),
        ];

        string staticPath = Path.Combine(_root, "unnamed-static.gltf");
        WriteGltf(staticPath,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            nodes,
            [0]);
        var staticSource = new ModelSource();
        staticSource.ReadFrom(new Uri(staticPath));
        var staticModel = new Model3D { Source = { Value = staticSource } };
        Assert.That(staticModel.Children.Single(), Is.TypeOf<MeshObject3D>());

        string animatedPath = Path.Combine(_root, "unnamed-animated.gltf");
        WriteGltf(animatedPath,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            nodes,
            [0],
            [new GltfAnimation("Move",
            [
                VectorChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
            ])]);
        var animatedSource = new ModelSource();
        animatedSource.ReadFrom(new Uri(animatedPath));
        var animatedModel = new Model3D { Source = { Value = animatedSource } };
        animatedModel.Scale.Value = Vector3.One;
        Assert.That(animatedModel.Children.Single(), Is.TypeOf<Group3D>());
        Group3D node = (Group3D)animatedModel.Children.Single();
        Assert.That(node.Position.Value, Is.EqualTo(Vector3.Zero));
        Assert.That(animatedModel.AnimatableAnimationIndices(), Is.EqualTo(new[] { 0 }));
        animatedModel.ApplyAnimation(0);
        Assert.That(node.Position.GetKeyFrameAnimation(), Is.Not.Null);
        Assert.That(node.Position.Evaluate(new CompositionContext(MediaTime.FromSeconds(1))),
            Is.EqualTo(new Vector3(1, 0, 0)));
    }

    [Test]
    public void Root_group_that_takes_its_name_from_its_mesh_is_kept()
    {
        string path = Path.Combine(_root, "named-mesh-root.gltf");
        WriteGltf(path,
            [MeshDef("Body", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0])), MeshDef("Lid", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node(null, mesh: 0, children: [1]), Node("Lid", mesh: 1, translation: [0, 1, 0])],
            [0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        var model = new Model3D { Source = { Value = source } };

        var group = (Group3D)model.Children.Single();
        Assert.That(group.Name.Value, Is.EqualTo("Body"));
        Assert.That(group.Children.Select(child => child.Name.Value), Is.EqualTo(new[] { "Body", "Lid" }));
    }

    [Test]
    public void Nodes_with_the_same_name_do_not_get_the_animation_of_each_other()
    {
        string path = Path.Combine(_root, "same-names.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Wheel", mesh: 0), Node("Wheel", mesh: 0, translation: [5, 0, 0]), Node("Door", mesh: 0)],
            [0, 1, 2],
            [new GltfAnimation("Move",
            [
                VectorChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
                VectorChannel(2, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
            ])]);
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));

        Assert.That(source.RootNode!.Children.Select(node => node.Animations[0] != null),
            Is.EqualTo(new[] { false, false, true }));
    }

    [Test]
    public void Animation_of_joints_without_meshes_offers_nothing()
    {
        string path = Path.Combine(_root, "joints-animated.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [
                Node("Skeleton", children: [1]),
                Node("Joint"),
                Node("Part", mesh: 0),
            ],
            [0, 2],
            [new GltfAnimation("Rig",
            [
                RotationChannel(1, [0f, 1f],
                [
                    Quaternion.Identity,
                    Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2),
                ]),
            ])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        Assert.Multiple(() =>
        {
            Assert.That(source.AnimationNames, Is.EqualTo(new[] { "Rig" }));
            Assert.That(model.AnimatableAnimationIndices(), Is.Empty);
        });
        model.ApplyAnimation(0);
    }

    [Test]
    public void Flat_and_old_baked_models_have_nothing_to_apply()
    {
        string flatPath = Path.Combine(_root, "flat.gltf");
        WriteGltf(flatPath,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0, matrix: [1, 0, 0, 0, 0.5f, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1])],
            [0],
            [new GltfAnimation("Move",
            [
                VectorChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
            ])]);
        var flatSource = new ModelSource();
        flatSource.ReadFrom(new Uri(flatPath));
        var flatModel = new Model3D { Source = { Value = flatSource } };
        Assert.Multiple(() =>
        {
            Assert.That(flatSource.HasNodeTree, Is.False);
            Assert.That(flatModel.AnimatableAnimationIndices(), Is.Empty);
            Assert.That(flatModel.CanApplyAnimation(), Is.False);
        });
        flatModel.ApplyAnimation(0);

        string oldPath = Path.Combine(_root, "old.gltf");
        WriteGltf(oldPath,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Move",
            [
                VectorChannel(0, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
            ])]);
        var oldSource = new ModelSource();
        oldSource.ReadFrom(new Uri(oldPath));
        var oldModel = new Model3D { Source = { Value = oldSource } };
        var oldPart = (MeshObject3D)oldModel.Children.Single();
        var oldMesh = (ModelMesh)oldPart.Mesh.Value!;
        oldMesh.IsLocal = false;
        Assert.Multiple(() =>
        {
            Assert.That(oldModel.CanApplyAnimation(), Is.False);
        });
        oldModel.ApplyAnimation(0);
        Assert.Multiple(() =>
        {
            Assert.That(oldPart.Position.GetKeyFrameAnimation(), Is.Null);
            Assert.That(oldPart.Rotation.GetKeyFrameAnimation(), Is.Null);
            Assert.That(oldPart.Scale.GetKeyFrameAnimation(), Is.Null);
        });
    }

    [Test]
    public void Renamed_moved_or_deleted_parts_do_not_stop_the_others_from_being_animated()
    {
        string path = Path.Combine(_root, "parts.gltf");
        WriteGltf(path,
            [
                MeshDef("MeshA", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0])),
                MeshDef("MeshB", Primitive([0, 0, 0, 2, 0, 0, 0, 1, 0])),
                MeshDef("MeshC", Primitive([0, 0, 0, 3, 0, 0, 0, 1, 0])),
            ],
            [
                Node("Model", children: [1, 2, 3]),
                Node("A", mesh: 0),
                Node("B", mesh: 1),
                Node("C", mesh: 2),
            ],
            [0],
            [new GltfAnimation("Move",
            [
                VectorChannel(1, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
                VectorChannel(2, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
                VectorChannel(3, "translation", [0f, 1f], [0, 0, 0, 1, 0, 0]),
            ])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Scale.Value = Vector3.One;
        var group = (Group3D)model.Children.Single();
        var partA = (MeshObject3D)group.Children[0];
        var partB = (MeshObject3D)group.Children[1];
        var partC = (MeshObject3D)group.Children[2];
        partA.Name.Value = "RenamedA";
        partA.Position.Value = new Vector3(5, 6, 7);
        group.Children.Remove(partB);

        model.ApplyAnimation(0);

        Assert.Multiple(() =>
        {
            Assert.That(model.CanApplyAnimation(), Is.True);
            Assert.That(partA.Position.GetKeyFrameAnimation(), Is.Not.Null);
            Assert.That(partA.Position.Value, Is.EqualTo(new Vector3(5, 6, 7)));
            Assert.That(partC.Position.GetKeyFrameAnimation(), Is.Not.Null);
            Assert.That(group.Children, Does.Not.Contain(partB));
        });
        Assert.That(partC.Position.Evaluate(new CompositionContext(MediaTime.FromSeconds(1))),
            Is.EqualTo(new Vector3(1, 0, 0)));
    }

    [Test]
    public void Animation_follows_the_element_start_time()
    {
        string path = Path.Combine(_root, "element.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 20, 0, 0, 0, 20, 20]))],
            [Node("Part", mesh: 0)],
            [0],
            [new GltfAnimation("Move",
            [
                VectorChannel(0, "translation", [0.5f, 1.5f], [0, 0, 0, 2, 0, 0]),
            ])]);

        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Scale.Value = Vector3.One;
        model.ApplyAnimation(0);
        var part = (MeshObject3D)model.Children.Single();
        var element = new Element
        {
            Start = { Value = MediaTime.FromSeconds(3) },
            Length = { Value = MediaTime.FromSeconds(4) },
        };
        var root = new VirtualProjectRoot();
        ((IModifiableHierarchical)root).AddChild(element);
        element.AddObject(model);
        Assert.That(part.Start, Is.EqualTo(MediaTime.FromSeconds(3)));

        using var resource = (Object3D.Resource)part.ToResource(
            new CompositionContext(MediaTime.FromSeconds(3.5)));
        Matrix4x4 world = resource.GetWorldMatrix();
        Assert.That(Vector3.Distance(world.Translation, new Vector3(0, 0, 0)), Is.LessThan(1e-3f));
        using var resourceLater = (Object3D.Resource)part.ToResource(
            new CompositionContext(MediaTime.FromSeconds(4.0)));
        Assert.That(Vector3.Distance(resourceLater.GetWorldMatrix().Translation, new Vector3(1, 0, 0)),
            Is.LessThan(1e-3f));
    }

    [Test]
    public void Save_reopen_and_relink_keep_applied_key_frames()
    {
        string path = Path.Combine(_root, "saved-animation.gltf");
        WriteGltf(path,
            [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [Node("Part", mesh: 0)],
            [0],
            [
                new GltfAnimation("Move",
                [
                    VectorChannel(0, "translation", [0.5f, 1.5f], [0, 0, 0, 2, 0, 0]),
                    RotationChannel(0, [0.5f, 1.5f],
                    [
                        Quaternion.Identity,
                        Quaternion.CreateFromAxisAngle(Vector3.UnitX, MathF.PI / 2),
