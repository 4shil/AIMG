using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Graphics3D;
using Beutl.Graphics3D.Materials;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.Serialization;
using AssimpApi = Silk.NET.Assimp.Assimp;
using PostProcessSteps = Silk.NET.Assimp.PostProcessSteps;

namespace Beutl.UnitTests.Engine.Graphics3D;

public sealed class ModelNodeImportTests
{
    private string _root = null!;

    [SetUp]
    public void SetUp() => _root = Directory.CreateTempSubdirectory("model-node-import-").FullName;

    [TearDown]
    public void TearDown() => Directory.Delete(_root, recursive: true);

    private sealed record MeshExpectation(
        string? Name, int Material, Vector3[] Positions, Vector3[] Normals, uint[] Indices);

    private static readonly Vector3 s_nestedNormal = new(-0.059874374f, -0.4743417f, 0.8783024f);

    [TestCase("nested")]
    [TestCase("mirror")]
    [TestCase("shared")]
    [TestCase("two-objects")]
    [TestCase("two-materials")]
    [TestCase("zup-dae")]
    [TestCase("zup-3ds")]
    public void Baked_data_matches_recorded_values_and_created_objects_have_the_same_world_positions(string file)
    {
        string path = WriteFile(file);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        AssertBakedData(source, Expectations(file));
        for (int i = 0; i < source.MeshCount; i++)
            AssertWindingConsistent(source.GetMeshData(i));

        var model = new Model3D { Source = { Value = source } };
        AssertCreatedObjectsMatchBaked(model, source);
    }

    [Test]
    public void Nested_gltf_builds_groups_with_node_names_and_exact_transforms()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(source.HasNodeTree, Is.True);
        ModelNode root = source.RootNode!;
        ModelNode fingerNode = root.Children.Single();
        ModelNode tipNode = fingerNode.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(root.Name, Is.EqualTo("Arm"));
            Assert.That(root.Position, Is.EqualTo(new Vector3(10, -20, -30)));
            Assert.That(root.Rotation, Is.EqualTo(new Vector3(45, -30, -60)));
            Assert.That(root.Scale, Is.EqualTo(new Vector3(2, 2, 2)));
            Assert.That(root.MeshIndices, Is.Empty);
            Assert.That(fingerNode.Name, Is.EqualTo("Finger"));
            Assert.That(fingerNode.Rotation, Is.EqualTo(new Vector3(90, 0, 0)));
            Assert.That(fingerNode.Scale, Is.EqualTo(new Vector3(3, 1, 2)));
            Assert.That(tipNode.Name, Is.EqualTo("Tip"));
            Assert.That(tipNode.MeshIndices, Is.EqualTo(new[] { 0 }));
        });

        Assert.That(model.Children, Has.Count.EqualTo(1));
        var arm = (Group3D)model.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(arm.Name.Value, Is.EqualTo("Arm"));
            Assert.That(arm.Position.Value, Is.EqualTo(new Vector3(10, -20, -30)));
            Assert.That(arm.Rotation.Value, Is.EqualTo(new Vector3(45, -30, -60)));
            Assert.That(arm.Scale.Value, Is.EqualTo(new Vector3(2, 2, 2)));
        });
        var finger = (Group3D)arm.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(finger.Name.Value, Is.EqualTo("Finger"));
            Assert.That(finger.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(finger.Rotation.Value, Is.EqualTo(new Vector3(90, 0, 0)));
            Assert.That(finger.Scale.Value, Is.EqualTo(new Vector3(3, 1, 2)));
        });
        var tip = (MeshObject3D)finger.Children.Single();
        var tipMesh = (ModelMesh)tip.Mesh.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(tip.Name.Value, Is.EqualTo("Tip"));
            Assert.That(tip.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(tip.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(tip.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(tipMesh.SourceMeshIndex, Is.EqualTo(0));
            Assert.That(tipMesh.IsLocal, Is.True);
        });

        MeshData local = source.GetLocalMeshData(0);
        Assert.Multiple(() =>
        {
            Assert.That(local.Vertices[0].Position, Is.EqualTo(new Vector3(0, 0, 0)));
            Assert.That(local.Vertices[1].Position, Is.EqualTo(new Vector3(1, 0, 0)));
            Assert.That(local.Vertices[2].Position, Is.EqualTo(new Vector3(0, -1, -1)));
            Assert.That(local.Indices, Is.EqualTo(new uint[] { 2, 1, 0 }));
        });
    }

    [Test]
    public void Shared_gltf_skips_empty_nodes_keeps_instances_and_uses_mesh_names_for_unnamed_nodes()
    {
        string path = WriteSharedAndMultiPrimitiveGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Object3D[] top = [.. model.Children];
        Assert.That(top, Has.Length.EqualTo(4));
        var first = (MeshObject3D)top[0];
        var second = (MeshObject3D)top[1];
        var multi = (Group3D)top[2];
        var unnamed = (MeshObject3D)top[3];
        Assert.Multiple(() =>
        {
            Assert.That(first.Name.Value, Is.EqualTo("InstanceA"));
            Assert.That(first.Position.Value, Is.EqualTo(new Vector3(1, 0, 0)));
            Assert.That(first.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(first.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(((ModelMesh)first.Mesh.Value!).SourceMeshIndex, Is.EqualTo(0));
            Assert.That(second.Name.Value, Is.EqualTo("InstanceB"));
            Assert.That(second.Position.Value, Is.EqualTo(new Vector3(-1, 0, 0)));
            Assert.That(((ModelMesh)second.Mesh.Value!).SourceMeshIndex, Is.EqualTo(1));
            Assert.That(multi.Name.Value, Is.EqualTo("MultiPart"));
            Assert.That(multi.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(multi.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(multi.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(multi.Children, Has.Count.EqualTo(2));
            Assert.That(multi.Children[0].Name.Value, Is.EqualTo("Panel-0"));
            Assert.That(multi.Children[1].Name.Value, Is.EqualTo("Panel-1"));
            Assert.That(((ModelMesh)((MeshObject3D)multi.Children[0]).Mesh.Value!).SourceMeshIndex, Is.EqualTo(2));
            Assert.That(((ModelMesh)((MeshObject3D)multi.Children[1]).Mesh.Value!).SourceMeshIndex, Is.EqualTo(3));
            Assert.That(unnamed.Name.Value, Is.EqualTo("UnnamedHolderMesh"));
            Assert.That(unnamed.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(unnamed.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(unnamed.Scale.Value, Is.EqualTo(Vector3.One));
            Assert.That(((ModelMesh)unnamed.Mesh.Value!).SourceMeshIndex, Is.EqualTo(4));
        });
    }

    [Test]
    public void Obj_files_build_parts_with_object_and_mesh_names()
    {
        string twoObjectsPath = WriteTwoObjectObj(_root);
        var twoSource = new ModelSource();
        twoSource.ReadFrom(new Uri(twoObjectsPath));
        var twoModel = new Model3D { Source = { Value = twoSource } };
        Object3D[] twoChildren = [.. twoModel.Children];
        Assert.Multiple(() =>
        {
            Assert.That(twoChildren, Has.Length.EqualTo(2));
            Assert.That(twoChildren[0], Is.TypeOf<MeshObject3D>());
            Assert.That(twoChildren[0].Name.Value, Is.EqualTo("Alpha"));
            Assert.That(twoChildren[1].Name.Value, Is.EqualTo("Beta"));
            Assert.That(((ModelMesh)((MeshObject3D)twoChildren[0]).Mesh.Value!).SourceMeshIndex, Is.EqualTo(0));
            Assert.That(((ModelMesh)((MeshObject3D)twoChildren[1]).Mesh.Value!).SourceMeshIndex, Is.EqualTo(1));
            Assert.That(twoChildren[0].Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(twoChildren[1].Position.Value, Is.EqualTo(Vector3.Zero));
        });

        string twoMaterialsPath = WriteTwoMaterialObj(_root);
        var materialsSource = new ModelSource();
        materialsSource.ReadFrom(new Uri(twoMaterialsPath));
        var materialsModel = new Model3D { Source = { Value = materialsSource } };
        var multi = (Group3D)materialsModel.Children.Single();
        Object3D[] materialChildren = [.. multi.Children];
        Assert.Multiple(() =>
        {
            Assert.That(multi.Name.Value, Is.EqualTo("Multi"));
            Assert.That(materialChildren, Has.Length.EqualTo(2));
            Assert.That(materialChildren[0].Name.Value, Is.EqualTo("Multi"));
            Assert.That(materialChildren[1].Name.Value, Is.EqualTo("Green"));
            Assert.That(materialChildren[0].Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(materialChildren[1].Position.Value, Is.EqualTo(Vector3.Zero));
            var firstMesh = (ModelMesh)((MeshObject3D)materialChildren[0]).Mesh.Value!;
            var secondMesh = (ModelMesh)((MeshObject3D)materialChildren[1]).Mesh.Value!;
            Assert.That(firstMesh.SourceMeshIndex, Is.EqualTo(0));
            Assert.That(secondMesh.SourceMeshIndex, Is.EqualTo(1));
            Assert.That(((PBRMaterial)materialChildren[0].Material.Value!).Albedo.Value,
                Is.EqualTo(materialsSource.GetMaterialData(firstMesh.SourceMeshIndex >= 0
                    ? materialsSource.GetLocalMeshData(0).MaterialIndex : 0).Albedo));
            Assert.That(((PBRMaterial)materialChildren[1].Material.Value!).Albedo.Value,
                Is.EqualTo(materialsSource.GetMaterialData(materialsSource.GetLocalMeshData(1).MaterialIndex).Albedo));
            Assert.That(materialChildren[0].Material.Value, Is.Not.SameAs(materialChildren[1].Material.Value));
        });

        string unnamedPath = WriteUnnamedObj(_root);
        var unnamedSource = new ModelSource();
        unnamedSource.ReadFrom(new Uri(unnamedPath));
        var unnamedModel = new Model3D { Source = { Value = unnamedSource } };
        var unnamedChild = (MeshObject3D)unnamedModel.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(unnamedSource.GetLocalMeshData(0).Name, Is.EqualTo("defaultobject"));
            Assert.That(unnamedChild.Name.Value, Is.EqualTo(string.Empty));
        });
    }

    [Test]
    public void Mirrored_gltf_stores_mirrored_local_vertices_without_mirroring_object_scale()
    {
        string path = WriteMirrorGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        var root = (Group3D)model.Children.Single();
        var outer = (MeshObject3D)root.Children[0];
        var pivot = (Group3D)root.Children[1];
        var inner = (MeshObject3D)pivot.Children[1];

        Assert.Multiple(() =>
        {
            Assert.That(outer.Name.Value, Is.EqualTo("OuterMesh"));
            Assert.That(pivot.Name.Value, Is.EqualTo("Pivot"));
            Assert.That(pivot.Rotation.Value, Is.EqualTo(new Vector3(0, 0, 90)));
            Assert.That(inner.Name.Value, Is.EqualTo("InnerMirror"));
            Assert.That(inner.Position.Value, Is.EqualTo(new Vector3(0, -1, 0)));
            Assert.That(root.Scale.Value.X, Is.GreaterThan(0));
            Assert.That(pivot.Scale.Value.X, Is.GreaterThan(0));
            Assert.That(inner.Scale.Value.X, Is.GreaterThan(0));
        });
        MeshData outerLocal = source.GetLocalMeshData(0);
        MeshData innerLocal = source.GetLocalMeshData(2);
        Assert.Multiple(() =>
        {
            Assert.That(outerLocal.Vertices[1].Position, Is.EqualTo(new Vector3(-1, 0, 0)));
            Assert.That(outerLocal.Indices, Is.EqualTo(new uint[] { 0, 1, 2 }));
            Assert.That(innerLocal.Vertices[1].Position, Is.EqualTo(new Vector3(0.25f, 0, 0)));
            Assert.That(innerLocal.Indices, Is.EqualTo(new uint[] { 2, 1, 0 }));
        });
    }

    [TestCase("shear")]
    [TestCase("zero-scale")]
    public void Non_decomposable_gltf_nodes_import_flat_with_baked_vertices(string kind)
    {
        string path = WriteFallbackFile(kind);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.HasNodeTree, Is.False);
        Assert.That(source.RootNode, Is.Null);

        var model = new Model3D { Source = { Value = source } };
        Assert.That(model.Children, Has.Count.EqualTo(source.MeshCount));
        Assert.That(model.Children.All(child => child is MeshObject3D), Is.True);
        MeshObject3D child = (MeshObject3D)model.Children.Single();
        var mesh = (ModelMesh)child.Mesh.Value!;
        MeshData baked = source.GetMeshData(0);
        Assert.Multiple(() =>
        {
            Assert.That(mesh.IsLocal, Is.False);
            Assert.That(mesh.SourceMeshIndex, Is.EqualTo(0));
            Assert.That(mesh.Vertices.Value, Has.Length.EqualTo(baked.Vertices.Length));
            Assert.That(mesh.Indices.Value, Is.EqualTo(baked.Indices));
            Assert.That(child.Position.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(child.Rotation.Value, Is.EqualTo(Vector3.Zero));
            Assert.That(child.Scale.Value, Is.EqualTo(Vector3.One));
        });
        if (kind == "shear")
        {
            AssertBakedData(source, [new MeshExpectation(
                "ShearMesh", 0,
                [new(5, -6, -7), new(6, -6, -7), new(5.5f, -7, -7)],
                [new(0, 0, -1), new(0, 0, -1), new(0, 0, -1)],
                [2, 1, 0])]);
        }
        else
        {
            Assert.That(baked.Vertices.Select(vertex => vertex.Position),
                Is.EqualTo(new Vector3[] { new(1, -2, -3), new(1, -2, -3), new(1, -3, -3) }));
        }
    }

    [Test]
    public void Relink_to_a_file_without_usable_nodes_keeps_local_vertices_below_the_moved_parts()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        var part = (MeshObject3D)((Group3D)((Group3D)model.Children.Single()).Children.Single()).Children.Single();

        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(WriteShearGltf(_root)));
        source.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        var mesh = (ModelMesh)part.Mesh.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(source.HasNodeTree, Is.False);
            Assert.That(mesh.IsLocal, Is.True);
            Assert.That(mesh.Vertices.Value.Select(vertex => vertex.Position),
                Is.EqualTo(new Vector3[] { new(0, 0, 0), new(1, 0, 0), new(0, -1, 0) }));
        });
    }

    [Test]
    public void A_sheared_node_without_a_mesh_below_it_does_not_flatten_the_file()
    {
        string path = Path.Combine(_root, "helper.gltf");
        WriteGltf(path, [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
        [
            NodeJson("Helper", children: [1], matrix: [1, 0, 0, 0, 0.5f, 1, 0, 0, 0, 0, 1, 0, 5, 6, 7, 1]),
            NodeJson("HelperTip", scale: [0, 1, 1]),
            NodeJson("Part", mesh: 0, translation: [1, 2, 3]),
        ], [0, 2]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Object3D part = model.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(part.Name.Value, Is.EqualTo("Part"));
            Assert.That(part.Position.Value, Is.EqualTo(new Vector3(1, -2, -3)));
        });
        AssertCreatedObjectsMatchBaked(model, source);
    }

    [Test]
    public void A_named_node_without_a_transform_stays_a_group_and_an_unnamed_one_does_not()
    {
        string path = Path.Combine(_root, "joints.gltf");
        WriteGltf(path, [MeshDef("HandMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
        [
            NodeJson("Arm", children: [1], translation: [1, 0, 0]),
            NodeJson("Joint", children: [2]),
            NodeJson(null, children: [3]),
            NodeJson("Hand", mesh: 0, translation: [2, 0, 0]),
        ], [0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        var arm = (Group3D)model.Children.Single();
        var joint = (Group3D)arm.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(joint.Name.Value, Is.EqualTo("Joint"));
            Assert.That(joint.Children.Single().Name.Value, Is.EqualTo("Hand"));
        });
    }

    // The second node mirrors. With a shear in the third one the whole file is imported flat.
    [TestCase(false)]
    [TestCase(true)]
    public void Baked_tangents_follow_the_texture_on_the_transformed_surface(bool sheared)
    {
        string path = Path.Combine(_root, "textured.gltf");
        WriteGltf(path,
            [MeshDef("Textured", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 1], textureCoordinates: [0, 0, 1, 0.5f, 0, 1]))],
            [
                NodeJson("Stretched", mesh: 0, scale: [2, 3, 0.5f]),
                NodeJson("Mirrored", mesh: 0, scale: [-2, 3, 0.5f]),
                NodeJson("Third", mesh: 0,
                    matrix: [1, 0, 0, 0, sheared ? 0.5f : 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]),
            ], [0, 1, 2]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        Assert.That(source.HasNodeTree, Is.EqualTo(!sheared));

        var signs = new List<float>();
        for (int i = 0; i < source.MeshCount; i++)
        {
            var vertices = source.GetMeshData(i).Vertices;
            Vector3 edge1 = vertices[1].Position - vertices[0].Position;
            Vector3 edge2 = vertices[2].Position - vertices[0].Position;
            Vector2 uv1 = vertices[1].TexCoord - vertices[0].TexCoord;
            Vector2 uv2 = vertices[2].TexCoord - vertices[0].TexCoord;
            float area = (uv1.X * uv2.Y) - (uv2.X * uv1.Y);
            Vector3 alongU = Vector3.Normalize(((edge1 * uv2.Y) - (edge2 * uv1.Y)) / area);
            Vector3 alongV = Vector3.Normalize(((edge2 * uv1.X) - (edge1 * uv2.X)) / area);
            Vector4 tangent = vertices[0].Tangent;
            var direction = new Vector3(tangent.X, tangent.Y, tangent.Z);
            AssertVector(direction, alongU, $"tangent of mesh {i}", 1e-3f);
            signs.Add(MathF.Sign(Vector3.Dot(Vector3.Cross(vertices[0].Normal, direction) * tangent.W, alongV)));
        }

        Assert.That(signs.Distinct().Count(), Is.EqualTo(1), "A mirrored surface keeps the side of its bitangent.");
    }

    [Test]
    public void A_named_root_without_a_transform_stays_a_group()
    {
        string path = Path.Combine(_root, "rig.gltf");
        WriteGltf(path, [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]))],
            [NodeJson("Rig", children: [1]), NodeJson("Part", mesh: 0)], [0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        var rig = (Group3D)model.Children.Single();
        Assert.That(rig.Name.Value, Is.EqualTo("Rig"));
        Assert.That(rig.Children.Single().Name.Value, Is.EqualTo("Part"));
    }

    [Test]
    public void Names_that_another_format_makes_up_are_kept_and_unnamed_meshes_have_none()
    {
        string path = Path.Combine(_root, "names.gltf");
        WriteGltf(path,
            [MeshDef("Panel", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0])), MeshDef(null, Primitive([0, 0, 0, 1, 0, 0, 0, 1, 1]))],
            [NodeJson("defaultobject", mesh: 0), NodeJson("3DSMesh_1", mesh: 0), NodeJson(null, mesh: 1)], [0, 1, 2]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Children.Select(child => child.Name.Value),
            Is.EqualTo(new[] { "defaultobject", "3DSMesh_1", "" }));
    }

    [Test]
    public void Relink_to_a_file_with_its_nodes_in_another_order_keeps_each_part_with_its_shape()
    {
        GltfMeshDef small = MeshDef("SmallMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]));
        GltfMeshDef large = MeshDef("LargeMesh", Primitive([0, 0, 0, 5, 0, 0, 0, 5, 0]));
        string path = Path.Combine(_root, "order.gltf");
        WriteGltf(path, [small, large],
            [NodeJson("A", mesh: 0, translation: [10, 0, 0]), NodeJson("B", mesh: 1, translation: [20, 0, 0])], [0, 1]);
        string reordered = Path.Combine(_root, "reordered.gltf");
        WriteGltf(reordered, [small, large],
            [NodeJson("New", mesh: 0), NodeJson("B", mesh: 1, translation: [20, 0, 0]), NodeJson("A", mesh: 0, translation: [10, 0, 0])],
            [0, 1, 2]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        Guid[] ids = [.. model.Children.Select(child => child.Id.Value)];
        var saved = new Uri(Path.Combine(_root, "order.json"));
        CoreSerializer.StoreToUri(model, saved);
        model = CoreSerializer.RestoreFromUri<Model3D>(saved);

        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(reordered));
        model.Source.Value!.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        Assert.That(model.Children, Has.Count.EqualTo(3));
        Assert.Multiple(() =>
        {
            Assert.That(model.Children.Take(2).Select(child => child.Id.Value), Is.EqualTo(ids));
            Assert.That(Width(model.Children[0]), Is.EqualTo(1));
            Assert.That(Width(model.Children[1]), Is.EqualTo(5));
            Assert.That(Width(model.Children[2]), Is.EqualTo(1));
        });

        static float Width(Object3D obj)
            => ((ModelMesh)((MeshObject3D)obj).Mesh.Value!).Vertices.Value.Max(vertex => vertex.Position.X);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Relink_keeps_the_edits_of_a_renamed_part_only_when_its_shape_stayed(bool otherShape)
    {
        GltfMeshDef first = MeshDef("FirstMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 0]));
        GltfMeshDef second = MeshDef("SecondMesh", Primitive([0, 0, 0, 5, 0, 0, 0, 0.1f, 0.7f]));
        GltfMeshDef third = MeshDef("ThirdMesh", Primitive([0, 0, 0, 9, 0, 0, 0, 9, 0]));
        string path = Path.Combine(_root, "names.gltf");
        WriteGltf(path, [first, second],
            [NodeJson("A", mesh: 0), NodeJson("B", mesh: 1, translation: [20, 0, 0])], [0, 1]);
        string renamed = Path.Combine(_root, "renamed.gltf");
        WriteGltf(renamed, [first, otherShape ? third : second],
            [NodeJson("A", mesh: 0), NodeJson("C", mesh: 1, translation: [20, 0, 0])], [0, 1]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        model.Children[1].Name.Value = "Edited";
        Guid id = model.Children[1].Id.Value;
        var saved = new Uri(Path.Combine(_root, "names.json"));
        CoreSerializer.StoreToUri(model, saved);
        model = CoreSerializer.RestoreFromUri<Model3D>(saved);

        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(renamed));
        model.Source.Value!.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        Assert.That(model.Children, Has.Count.EqualTo(2));
        Assert.That(model.Children[1].Id.Value == id, Is.EqualTo(!otherShape));
        Assert.That(model.Children[1].Name.Value, Is.EqualTo(otherShape ? "ThirdMesh" : "Edited"));
    }

    [Test]
    public void A_tiny_scale_is_not_rounded_away()
    {
        float tiny = MathF.Pow(2, -17);
        string path = Path.Combine(_root, "tiny.gltf");
        WriteGltf(path, [MeshDef("TinyMesh", Primitive([0, 0, 0, 65536, 0, 0, 0, 1, 1]))],
            [NodeJson("Tiny", mesh: 0, scale: [tiny, 1, 1])], [0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Children.Single().Scale.Value.X, Is.EqualTo(tiny).Within(1e-3f * tiny));
    }

    [Test]
    public void A_surface_that_survives_a_zero_scale_gets_its_new_normal()
    {
        string path = Path.Combine(_root, "flattened.gltf");
        WriteGltf(path, [MeshDef("FlatMesh", Primitive([0, 0, 0, 1, 1, 0, 0, 0, 1]))],
            [NodeJson("Flat", mesh: 0, scale: [0, 1, 1])], [0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        foreach (Vertex3D vertex in source.GetMeshData(0).Vertices)
            Assert.That(MathF.Abs(vertex.Normal.X), Is.EqualTo(1).Within(1e-4f));
    }

    [TestCase(1)]
    [TestCase(100)]
    [TestCase(2.54f)]
    public void Fbx_units_set_the_initial_scale_and_leave_a_saved_scale_alone(float centimeters)
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\"," + centimeters.ToString(CultureInfo.InvariantCulture)));
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(centimeters)));

        model.Scale.Value = new Vector3(100);
        var saved = new Uri(Path.Combine(_root, "model.json"));
        CoreSerializer.StoreToUri(model, saved);
        model = CoreSerializer.RestoreFromUri<Model3D>(saved);
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
        model.Source.Value!.RelinkFrom(source);
        model.SynchronizeSourceGeometry();
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
    }

    [TestCase("float", 2.54f)]
    [TestCase("double", 2.54f)]
    public void Fbx_units_are_read_from_float_or_double_metadata(string numericType, float centimeters)
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
            $"\"UnitScaleFactor\", \"{numericType}\", \"Number\", \"\",{centimeters.ToString(CultureInfo.InvariantCulture)}"));
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(centimeters)));
    }

    [TestCase(1f)]
    [TestCase(100f)]
    public void An_explicit_scale_before_the_first_source_is_kept(float explicitScale)
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\",2.54"));
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D();
        model.Scale.Value = new Vector3(explicitScale);
        model.Source.Value = source;

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(explicitScale)));
    }

    [Test]
    public void Fbx_without_unit_metadata_keeps_the_default_scale()
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            "P: \"UnitScaleFactor\", \"double\", \"Number\", \"\",1", ""));
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
    }

    [Test]
    public void Clearing_the_source_does_not_make_the_scale_automatic_again()
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\",2.54"));
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(2.54f)));

        model.Source.Value = null;
        var other = new ModelSource();
        other.ReadFrom(new Uri(path));
        model.Source.Value = other;

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(2.54f)));
    }

    [TestCase(-1f)]
    public void Invalid_fbx_units_keep_the_default_scale(float centimeters)
    {
        string path = WritePivotFbx(_root);
        File.WriteAllText(path, File.ReadAllText(path).Replace(
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\",1",
            "\"UnitScaleFactor\", \"double\", \"Number\", \"\"," + centimeters.ToString(CultureInfo.InvariantCulture)));
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
    }

    // The first node has every rotation, offset and pivot of an FBX node, with a child below them.
    [Test]
    public void Fbx_pivots_keep_every_vertex_in_place_and_leave_no_helper_groups()
    {
        string path = WritePivotFbx(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Vector3[][] expected = ImportWithTransformsAppliedByAssimp(path);
        Assert.That(source.MeshCount, Is.EqualTo(expected.Length));
        for (int i = 0; i < expected.Length; i++)
        {
            Vector3[] actual = [.. source.GetMeshData(i).Vertices.Select(vertex => vertex.Position)];
            Assert.That(actual, Has.Length.EqualTo(expected[i].Length));
            for (int v = 0; v < actual.Length; v++)
                AssertVector(actual[v], expected[i][v], $"mesh {i} vertex {v}: {actual[v]} != {expected[i][v]}", 1e-3f);
        }

        Assert.That(source.HasNodeTree, Is.True);
        var pivoted = (Group3D)model.Children.Single();
        Assert.Multiple(() =>
        {
            Assert.That(pivoted.Name.Value, Is.EqualTo("Pivoted"));
            Assert.That(pivoted.Children, Has.Count.EqualTo(2));
            Assert.That(pivoted.Children, Has.All.TypeOf<MeshObject3D>());
            Assert.That(pivoted.Children[1].Name.Value, Is.EqualTo("Child"));
        });
    }

    [Test]
    public void A_slightly_sheared_node_in_small_units_imports_flat()
    {
        string path = Path.Combine(_root, "small.gltf");
        WriteGltf(path, [MeshDef("SmallMesh", Primitive([0, 0, 0, 1000, 0, 0, 0, 1000, 0]))],
        [
            NodeJson("Small", mesh: 0,
                matrix: [0.001f, 0, 0, 0, 0.00005f, 0.001f, 0, 0, 0, 0, 0.001f, 0, 0, 0, 0, 1]),
        ], [0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));

        Assert.That(source.HasNodeTree, Is.False);
        AssertVector(source.GetMeshData(0).Vertices[2].Position, new Vector3(0.05f, -1, 0));
    }

    [TestCase(89.9f, 30, 45)]
    [TestCase(89.993f, 0, 170)]
    public void A_nearly_vertical_node_keeps_its_rotation(float pitch, float yaw, float roll)
    {
        const float toRadians = MathF.PI / 180;
        string path = Path.Combine(_root, "vertical.gltf");
        WriteGltf(path, [MeshDef("PartMesh", Primitive([0, 0, 0, 1, 0, 0, 0, 1, 1]))],
        [
            NodeJson("Part", mesh: 0, rotation: Quaternion.CreateFromYawPitchRoll(
                yaw * toRadians, pitch * toRadians, roll * toRadians)),
        ], [0]);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(source.HasNodeTree, Is.True);
        AssertVector(model.Children.Single().Rotation.Value, new Vector3(pitch, -yaw, -roll), tolerance: 0.2f);
        AssertCreatedObjectsMatchBaked(model, source);
    }

    [Test]
    public void Saved_model_reopens_with_same_structure_world_positions_and_local_mark()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        string savedPath = Path.Combine(_root, "saved.json");
        CoreSerializer.StoreToUri(model, new Uri(savedPath));

        Model3D restored = CoreSerializer.RestoreFromUri<Model3D>(new Uri(savedPath));

        Assert.That(restored.Source.Value!.HasNodeTree, Is.True);
        Assert.That(restored.Children, Has.Count.EqualTo(model.Children.Count));
        AssertSameObject(model.Children[0], restored.Children[0]);
        Assert.That(CoreSerializer.SerializeToJsonObject(restored.Children[0]).ToJsonString(),
            Does.Contain("\"IsLocal\":true"));
        AssertCreatedObjectsMatchBaked(restored, restored.Source.Value!);
    }

    [Test]
    public void Relink_of_a_new_model_keeps_group_part_and_material_edits_and_uses_file_vertices()
    {
        string path = WriteNestedTransformGltf(_root);
        var source = new ModelSource();
        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };
        var group = (Group3D)model.Children.Single();
        var part = (MeshObject3D)((Group3D)group.Children.Single()).Children.Single();
        var originalMesh = (ModelMesh)part.Mesh.Value!;
        var originalVertices = originalMesh.Vertices.Value;
        var customMaterial = new PBRMaterial { Albedo = { Value = Colors.Red } };
        group.Position.Value = new Vector3(7, 8, 9);
        part.Name.Value = "CustomTip";
        part.Material.Value = customMaterial;
        part.Rotation.Value = new Vector3(15, 25, 35);

        string newPath = WriteNestedTransformGltf(
            _root, [0, 0, 0, 2, 0, 0, 0, 2, 1], "nested-updated.gltf");
        var loaded = new ModelSource();
        loaded.ReadFrom(new Uri(newPath));
        source.RelinkFrom(loaded);
        model.SynchronizeSourceGeometry();

        Assert.Multiple(() =>
        {
            Assert.That(model.Children.Single(), Is.SameAs(group));
            Assert.That(group.Position.Value, Is.EqualTo(new Vector3(7, 8, 9)));
            Assert.That(part.Name.Value, Is.EqualTo("CustomTip"));
            Assert.That(part.Material.Value, Is.SameAs(customMaterial));
            Assert.That(part.Rotation.Value, Is.EqualTo(new Vector3(15, 25, 35)));
            Assert.That(part.Mesh.Value, Is.SameAs(originalMesh));
            Assert.That(originalMesh.IsLocal, Is.True);
            Assert.That(originalMesh.Vertices.Value, Is.Not.EqualTo(originalVertices));
            Assert.That(originalMesh.Vertices.Value, Is.EqualTo(loaded.GetLocalMeshData(0).Vertices));
            Assert.That(originalMesh.Indices.Value, Is.EqualTo(loaded.GetLocalMeshData(0).Indices));
        });
    }

    // The axes that point up, to the front and to the right, with their signs.
    [TestCase(1, 1, 2, 1, 0, 1, TestName = "Fbx_with_Y_up_stands_upright")]
    [TestCase(2, 1, 1, -1, 0, 1, TestName = "Fbx_with_Z_up_stands_upright")]
    [TestCase(2, -1, 1, 1, 0, 1, TestName = "Fbx_with_negative_Z_up_stands_upright")]
    [TestCase(0, 1, 2, 1, 1, -1, TestName = "Fbx_with_X_up_stands_upright")]
    public void Fbx_stands_upright(int up, int upSign, int front, int frontSign, int right, int rightSign)
    {
        var upVertex = Vector3.Zero;
        upVertex[up] = 2 * upSign;
        var rightVertex = Vector3.Zero;
        rightVertex[right] = rightSign;
        string path = Path.Combine(_root, "axes.fbx");
        File.WriteAllText(path, FormattableString.Invariant($$"""
            ; FBX 7.4.0 project file
            FBXHeaderExtension:  {
            	FBXHeaderVersion: 1003
            	FBXVersion: 7400
            }
            GlobalSettings:  {
            	Version: 1000
            	Properties70:  {
            		P: "UpAxis", "int", "Integer", "",{{up}}
            		P: "UpAxisSign", "int", "Integer", "",{{upSign}}
            		P: "FrontAxis", "int", "Integer", "",{{front}}
            		P: "FrontAxisSign", "int", "Integer", "",{{frontSign}}
            		P: "CoordAxis", "int", "Integer", "",{{right}}
            		P: "CoordAxisSign", "int", "Integer", "",{{rightSign}}
            	}
            }
            Objects:  {
            	Geometry: 1000, "Geometry::Part", "Mesh" {
            		Vertices: *9 {
            			a: 0,0,0,{{rightVertex.X}},{{rightVertex.Y}},{{rightVertex.Z}},{{upVertex.X}},{{upVertex.Y}},{{upVertex.Z}}
            		}
            		PolygonVertexIndex: *3 {
            			a: 0,1,-3
            		}
            		GeometryVersion: 124
            	}
            	Model: 2000, "Model::Part", "Mesh" {
            		Version: 232
            	}
            }
            Connections:  {
            	C: "OO",2000,0
            	C: "OO",1000,2000
            }
            """));
        var source = new ModelSource();

        source.ReadFrom(new Uri(path));
        var model = new Model3D { Source = { Value = source } };

        Assert.That(model.Scale.Value, Is.EqualTo(new Vector3(100)));
        Vector3[] expected = [Vector3.Zero, new(1, 0, 0), new(0, -2, 0)];
        Vector3[] actual = [.. source.GetMeshData(0).Vertices.Select(vertex => vertex.Position)];
        for (int i = 0; i < expected.Length; i++)
            Assert.That(Vector3.Distance(actual[i], expected[i]), Is.LessThan(1e-5f), $"{actual[i]} != {expected[i]}");
    }

    [TestCase("zup-3ds", true, true)]
    [TestCase("zup-3ds", false, false)]
    [TestCase("zup-dae", true, false, Description = "Never laid down, so the file itself was turned.")]
    public void Relink_keeps_only_the_turn_of_a_file_that_an_older_version_laid_down(
        string file, bool sameShape, bool keepsTurn)
    {
        var source = new ModelSource();
        source.ReadFrom(new Uri(WriteFile(file)));
        MeshData data = source.GetMeshData(0);
        ImmutableArray<Vertex3D> laidDown =
        [
            .. data.Vertices.Select(vertex => new Vertex3D(
                LayDown(vertex.Position),
                LayDown(vertex.Normal),
                vertex.TexCoord,
                new Vector4(LayDown(vertex.Tangent.AsVector3()), vertex.Tangent.W))),
        ];
        var child = new MeshObject3D();
        var mesh = new ModelMesh
        {
            // With other texture coordinates than the file has now.
            Vertices =
            {
                Value =
                [
                    .. laidDown.Select(vertex => vertex with
                    {
                        Position = vertex.Position + (sameShape ? Vector3.Zero : new Vector3(0, 0.5f, 0)),
                        TexCoord = new Vector2(9, 9),
                    }),
                ],
            },
            Indices = { Value = data.Indices },
            SourceChildId = child.Id.Value,
            SourceMeshIndex = 0,
        };
        child.Mesh.Value = mesh;
        var model = new Model3D { Source = { Value = source } };
        model.Children.Clear();
        model.Children.Add(child);

        model.SynchronizeSourceGeometry();

        Assert.That(model.Children.Single(), Is.SameAs(child));
        Assert.That(mesh.Vertices.Value, Is.EqualTo(keepsTurn ? laidDown : data.Vertices));

        static Vector3 LayDown(Vector3 value) => new(value.X, value.Z, -value.Y);
    }

    [Test]
    public void Relink_of_an_old_project_keeps_baked_world_positions_and_flat_children()
    {
        string path = WriteNestedTransformGltf(_root);
        string jsonText = OldProjectJson.Replace("__SOURCE__", new Uri(path).AbsoluteUri);
        var json = (JsonObject)JsonNode.Parse(jsonText)!;
        var model = (Model3D)CoreSerializer.DeserializeFromJsonObject(json, typeof(Model3D))!;
        var source = model.Source.Value!;
        Assert.Multiple(() =>
        {
            Assert.That(source.HasNodeTree, Is.True);
            Assert.That(model.Children, Has.Count.EqualTo(1));
        });
        var child = (MeshObject3D)model.Children.Single();
        var mesh = (ModelMesh)child.Mesh.Value!;
        var material = child.Material.Value;
        Guid childId = child.Id.Value;
        Guid meshId = mesh.Id.Value;
        Guid sourceChildId = mesh.SourceChildId;
        int sourceMeshIndex = mesh.SourceMeshIndex;
        var beforePositions = mesh.Vertices.Value.Select(vertex => vertex.Position).ToArray();
