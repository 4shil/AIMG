using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio;
using Beutl.Collections;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Graphics3D.Meshes;
using Beutl.Graphics3D.Models;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// A merge patch is resolved into a full desired document, so every element reaches the applier on
// every apply_edit. Members whose serialized value did not change must keep their instances;
// otherwise each edit records equal-copy replacements across the whole timeline.
public sealed class ApplyEditHistoryScopeTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void Apply_edit_keeps_unchanged_pen_dash_array(bool rename)
    {
        var pen = new Pen { Name = { Value = "original" }, DashArray = { Value = [2, 3] } };
        CoreList<float>? original = pen.DashArray.Value;
        int changed = 0;
        pen.DashArray.ValueChanged += (_, _) => changed++;
        using var session = new AgentToolkitTestSession(pen);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: rename ? new JsonObject { [nameof(CoreObject.Name)] = "updated" } : new JsonObject(),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value?.ChangeCount, Is.EqualTo(rename ? 1 : 0));
            Assert.That(DescribeOperations(session.History.PeekUndo()), Is.EqualTo(rename
                ? new[] { $"{pen.Id.Value}:Name original -> updated" }
                : Array.Empty<string>()));
            Assert.That(pen.DashArray.Value, Is.SameAs(original));
            Assert.That(changed, Is.Zero);
        });

        if (rename)
        {
            Assert.That(session.History.Undo(), Is.True);
            Assert.That(pen.Name.Value, Is.EqualTo("original"));
            Assert.That(session.History.Redo(), Is.True);
            Assert.That(pen.Name.Value, Is.EqualTo("updated"));
            Assert.That(pen.DashArray.Value, Is.SameAs(original));
            Assert.That(changed, Is.Zero);
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Apply_edit_keeps_unchanged_mesh_arrays(bool rename)
    {
        var mesh = new ModelMesh
        {
            Name = { Value = "original" },
            Vertices = { Value = [new Vertex3D()] },
            Indices = { Value = [0] }
        };
        ImmutableArray<Vertex3D> vertices = mesh.Vertices.Value;
        ImmutableArray<uint> indices = mesh.Indices.Value;
        int changed = 0;
        mesh.Vertices.ValueChanged += (_, _) => changed++;
        mesh.Indices.ValueChanged += (_, _) => changed++;
        using var session = new AgentToolkitTestSession(mesh);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: rename ? new JsonObject { [nameof(CoreObject.Name)] = "updated" } : new JsonObject(),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value?.ChangeCount, Is.EqualTo(rename ? 1 : 0));
            Assert.That(DescribeOperations(session.History.PeekUndo()), Is.EqualTo(rename
                ? new[] { $"{mesh.Id.Value}:Name original -> updated" }
                : Array.Empty<string>()));
            Assert.That(mesh.Vertices.Value == vertices, Is.True);
            Assert.That(mesh.Indices.Value == indices, Is.True);
            Assert.That(changed, Is.Zero);
        });

        if (rename)
        {
            Assert.That(session.History.Undo(), Is.True);
            Assert.That(mesh.Name.Value, Is.EqualTo("original"));
            Assert.That(session.History.Redo(), Is.True);
            Assert.That(mesh.Name.Value, Is.EqualTo("updated"));
            Assert.That(mesh.Vertices.Value == vertices, Is.True);
            Assert.That(mesh.Indices.Value == indices, Is.True);
            Assert.That(changed, Is.Zero);
        }
    }

    [Test]
    public void Apply_edit_still_replaces_changed_pen_dash_array()
    {
        var pen = new Pen { DashArray = { Value = [2, 3] } };
        CoreList<float>? original = pen.DashArray.Value;
        using var session = new AgentToolkitTestSession(pen);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject { [nameof(Pen.DashArray)] = new JsonArray(4, 5) },
            schemaVersion: SchemaVersion.Current);
        CoreList<float>? applied = pen.DashArray.Value;

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value?.ChangeCount, Is.EqualTo(1));
            Assert.That(session.History.PeekUndo()?.Operations, Has.Count.EqualTo(1));
            Assert.That(applied, Is.EqualTo(new[] { 4f, 5f }));
            Assert.That(applied, Is.Not.SameAs(original));
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(pen.DashArray.Value, Is.SameAs(original));
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(pen.DashArray.Value, Is.SameAs(applied));
    }

    [Test]
    public void Apply_edit_records_only_the_patched_property_and_undo_redo_keep_unpatched_instances()
    {
        Scene scene = TestWorkspace.CreateScene();
        RectShape firstRect = AddRectElement(scene, "first", MediaTime.Zero, zIndex: 0);
        RectShape secondRect = AddRectElement(scene, "second", MediaTime.FromSeconds(2), zIndex: 1);
        Element second = scene.Children[1];
        object?[] firstNested = CaptureNested(firstRect);
        object?[] secondNested = CaptureNested(secondRect);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: CreateObjectPatch(second, secondRect, new JsonObject { [nameof(RectShape.Width)] = 200 }),
            schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(DescribeOperations(session.History.PeekUndo()), Is.EqualTo(new[] { $"{secondRect.Id.Value}:Width 100 -> 200" }));

        bool undone = session.History.Undo();
        float undoneWidth = secondRect.Width.Value;
        bool redone = session.History.Redo();

        Assert.Multiple(() =>
        {
            Assert.That(undone, Is.True);
            Assert.That(undoneWidth, Is.EqualTo(100f));
            Assert.That(redone, Is.True);
            Assert.That(secondRect.Width.Value, Is.EqualTo(200f));
            AssertSameNested(firstRect, firstNested);
            AssertSameNested(secondRect, secondNested);
        });
    }

    [Test]
    public void Apply_edit_changes_only_the_nested_value_whose_json_changed()
    {
        Scene scene = TestWorkspace.CreateScene();
        RectShape firstRect = AddRectElement(scene, "first", MediaTime.Zero, zIndex: 0);
        RectShape secondRect = AddRectElement(scene, "second", MediaTime.FromSeconds(2), zIndex: 1);
        Element second = scene.Children[1];
        object?[] firstNested = CaptureNested(firstRect);
        Transform? secondTransform = secondRect.Transform.Value;
        FilterEffect? secondFilterEffect = secondRect.FilterEffect.Value;
        var secondFill = (SolidColorBrush)secondRect.Fill.Value!;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: CreateObjectPatch(second, secondRect, new JsonObject
            {
                [nameof(Shape.Fill)] = new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(SolidColorBrush)),
                    [nameof(SolidColorBrush.Color)] = CoreSerializer.SerializeToJsonNode(Colors.Blue)
                }
            }),
            schemaVersion: SchemaVersion.Current);

        string[] operations = DescribeOperations(session.History.PeekUndo());
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            // The brush is changed in place, as in the editor (#2987).
            Assert.That(secondRect.Fill.Value, Is.SameAs(secondFill));
            Assert.That(secondFill.Color.Value, Is.EqualTo(Colors.Blue));
            Assert.That(operations, Is.EqualTo(new[] { $"{secondFill.Id.Value}:Color {Colors.White} -> {Colors.Blue}" }));
            Assert.That(secondRect.Transform.Value, Is.SameAs(secondTransform));
            Assert.That(secondRect.FilterEffect.Value, Is.SameAs(secondFilterEffect));
            AssertSameNested(firstRect, firstNested);
        });
    }

    // Custom members can be assigned unconditionally by Deserialize, just like clip transitions.
    private sealed class CustomSerializedTransformElement : Element
    {
        public CustomSerializedTransformElement()
        {
            ScanProperties<CustomSerializedTransformElement>();
        }

        [NotAutoSerialized]
        public IProperty<Transform?> CustomTransform { get; } = new ValueOnlyProperty<Transform?>(null);

        public override void Serialize(ICoreSerializationContext context)
        {
            base.Serialize(context);
            if (CustomTransform.Value != null)
            {
                context.SetValue(nameof(CustomTransform), CustomTransform.Value);
            }
        }

        public override void Deserialize(ICoreSerializationContext context)
        {
            base.Deserialize(context);
            CustomTransform.Value = context.GetValue<Transform>(nameof(CustomTransform));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Apply_edit_keeps_unchanged_members_that_deserialize_assigns_unconditionally(bool editAnotherElement)
    {
        Scene scene = TestWorkspace.CreateScene();
        CustomSerializedTransformElement element = AddCustomElement(scene);
        RectShape otherRect = AddRectElement(scene, "other", MediaTime.FromSeconds(2), zIndex: 1);
        Element otherElement = scene.Children[1];
        Transform? transform = element.CustomTransform.Value;
        ClipTransition? enter = element.EnterTransition.Value;
        ClipTransition? exit = element.ExitTransition.Value;
        int edited = 0;
        element.Edited += (_, _) => edited++;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: editAnotherElement
                ? CreateObjectPatch(otherElement, otherRect, new JsonObject { [nameof(RectShape.Width)] = 200 })
                : new JsonObject(),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value?.ChangeCount, Is.EqualTo(editAnotherElement ? 1 : 0));
            Assert.That(result.Value?.CreatedIdCount, Is.Zero);
            Assert.That(DescribeOperations(session.History.PeekUndo()), Is.EqualTo(editAnotherElement
                ? new[] { $"{otherRect.Id.Value}:Width 100 -> 200" }
                : Array.Empty<string>()));
            Assert.That(element.CustomTransform.Value, Is.SameAs(transform));
            Assert.That(element.EnterTransition.Value, Is.SameAs(enter));
            Assert.That(element.ExitTransition.Value, Is.SameAs(exit));
            Assert.That(edited, Is.Zero);
        });

        if (editAnotherElement)
        {
            Assert.That(session.History.Undo(), Is.True);
            Assert.That(otherRect.Width.Value, Is.EqualTo(100f));
            Assert.That(session.History.Redo(), Is.True);
            Assert.That(otherRect.Width.Value, Is.EqualTo(200f));
            Assert.Multiple(() =>
            {
                Assert.That(element.CustomTransform.Value, Is.SameAs(transform));
                Assert.That(element.EnterTransition.Value, Is.SameAs(enter));
                Assert.That(element.ExitTransition.Value, Is.SameAs(exit));
                Assert.That(edited, Is.Zero);
            });
        }
    }

    // A changed transition is applied in place, which ApplyEditTransitionsInPlaceTests covers.
    [TestCase(nameof(CustomSerializedTransformElement.CustomTransform), false)]
    [TestCase(nameof(Element.EnterTransition), true)]
    [TestCase(nameof(Element.ExitTransition), true)]
    [TestCase(nameof(CustomSerializedTransformElement.CustomTransform), true)]
    public void Apply_edit_changes_or_removes_only_the_requested_custom_member(string propertyName, bool remove)
    {
        Scene scene = TestWorkspace.CreateScene();
        CustomSerializedTransformElement element = AddCustomElement(scene);
        var properties = new Dictionary<string, Func<object?>>
        {
            [nameof(Element.EnterTransition)] = () => element.EnterTransition.Value,
            [nameof(Element.ExitTransition)] = () => element.ExitTransition.Value,
            [nameof(CustomSerializedTransformElement.CustomTransform)] = () => element.CustomTransform.Value,
        };
        var original = properties.ToDictionary(pair => pair.Key, pair => pair.Value());
        Func<object?> changedProperty = properties[propertyName];
        JsonObject? value = null;
        if (!remove)
        {
            value = DocumentJson.Serialize((ICoreSerializable)original[propertyName]!);
            value[nameof(TranslateTransform.X)] = 50;
        }

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject
                {
                    [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                    [propertyName] = value
                })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
