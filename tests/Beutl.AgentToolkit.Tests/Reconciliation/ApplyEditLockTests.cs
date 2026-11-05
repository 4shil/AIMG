using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Graphics.Transitions;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// Clip and layer locks are an editor rule (Scene.IsElementLocked). Agent edits follow it: a locked
// element cannot change, nothing lands on a locked layer, and only the user unlocks.
public sealed class ApplyEditLockTests
{
    private const int LockedLayer = 2;

    // MCP binds tool arguments with the Web serializer defaults, so a JsonObject argument, and every
    // clone of it, finds members whatever their case.
    private static readonly JsonNodeOptions s_mcpArguments = new() { PropertyNameCaseInsensitive = true };

    [TestCase("start")]
    [TestCase("delete")]
    [TestCase("insert")]
    public void Apply_edit_rejects_edits_under_a_locked_element_or_layer(string edit)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Locked title", zIndex: 0);
        locked.IsLocked.Value = true;
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        JsonObject patch = edit switch
        {
            "start" => ElementPatch(locked, new JsonObject { [nameof(Element.Start)] = TimeSpan.FromSeconds(5).ToString("c") }),
            "delete" => ElementPatch(locked, new JsonObject { ["$delete"] = true }),
            _ => InsertPatch("New title", LockedLayer),
        };

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, edit == "insert"
                ? Does.Contain($"Layer {LockedLayer} is locked").And.Contain("'New title'")
                : Does.Contain($"'Locked title' ({locked.Id.Value}) is locked"));
            Assert.That(result.Error.Hint, Does.Contain("ask the user to unlock"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
        });
    }

    [Test]
    public void Apply_edit_rejects_edits_to_an_element_on_a_locked_layer()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", LockedLayer);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(element, new JsonObject { [nameof(Element.ZIndex)] = 0 }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"is on locked layer {LockedLayer}"));
            Assert.That(result.Error.Target, Is.EqualTo($"$/Elements[Id={element.Id.Value}]"));
            Assert.That(element.ZIndex.Value, Is.EqualTo(LockedLayer));
        });
    }

    [Test]
    public void Apply_edit_rejects_moving_an_element_onto_a_locked_layer()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(element, new JsonObject { [nameof(Element.ZIndex)] = LockedLayer }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"Layer {LockedLayer} is locked"));
            Assert.That(element.ZIndex.Value, Is.Zero);
        });
    }

    [Test]
    public void Apply_edit_lets_an_agent_lock_elements_and_layers()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        Element onLockedLayer = AddElement(scene, "Caption", LockedLayer);
        var layer = new TimelineLayer { ZIndex = { Value = 1 } };
        scene.Layers.Add(layer);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(
                    new JsonObject { ["Id"] = element.Id.Value.ToString(), [nameof(Element.IsLocked)] = true },
                    new JsonObject { ["Id"] = onLockedLayer.Id.Value.ToString(), [nameof(Element.IsLocked)] = true }),
                ["Layers"] = new JsonArray(
                    new JsonObject { ["Id"] = layer.Id.Value.ToString(), [nameof(TimelineLayer.IsLocked)] = true }),
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(element.IsLocked.Value, Is.True);
            Assert.That(onLockedLayer.IsLocked.Value, Is.True);
            Assert.That(scene.IsLayerLocked(1), Is.True);
        });
    }

    [TestCase("element")]
    [TestCase("layer")]
    [TestCase("remove-layer")]
    [TestCase("move-layer")]
    public void Apply_edit_refuses_to_unlock_an_element_or_a_layer(string target)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        element.IsLocked.Value = true;
        var layer = new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } };
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        JsonObject patch = target switch
        {
            "element" => ElementPatch(element, new JsonObject { [nameof(Element.IsLocked)] = false }),
            "layer" => LayerPatch(layer, new JsonObject { [nameof(TimelineLayer.IsLocked)] = false }),
            "remove-layer" => LayerPatch(layer, new JsonObject { ["$delete"] = true }),
            _ => LayerPatch(layer, new JsonObject { [nameof(TimelineLayer.ZIndex)] = 3 }),
        };

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Message, Does.Contain("cannot").And.Contain("unlock"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.IsElementLocked(element), Is.True);
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    [Test]
    public void Apply_edit_keeps_editing_unlocked_content_beside_locks()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element unlocked = AddElement(scene, "Intro", zIndex: 0);
        Element locked = AddElement(scene, "Outro", zIndex: 1);
        locked.IsLocked.Value = true;
        var layer = new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } };
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        // Deleting the first element shifts the locked one in the Elements array, and a locked layer
        // keeps its name editable, as in the timeline.
        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject { ["Id"] = unlocked.Id.Value.ToString(), ["$delete"] = true }),
                ["Layers"] = new JsonArray(new JsonObject { ["Id"] = layer.Id.Value.ToString(), ["Name"] = "Music" }),
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(scene.Children, Is.EqualTo(new[] { locked }));
            Assert.That(scene.Layers.Single().Name.Value, Is.EqualTo("Music"));
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    [Test]
    public void Apply_edit_rejects_a_full_document_that_drops_a_locked_element()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        desired.Remove("Elements");

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({locked.Id.Value}) is locked"));
            Assert.That(scene.Children, Is.EqualTo(new[] { locked }));
        });
    }

    // A case-insensitive argument turns Layers into a new "layers" member: the diff sees the whole array
    // replaced while the applier drops the locked layer, so the edit is refused.
    [Test]
    public void Apply_edit_rejects_a_full_document_that_replaces_the_layers_while_one_is_locked()
    {
        Scene scene = TestWorkspace.CreateScene();
        AddElement(scene, "Title", zIndex: 0);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        desired.Remove("Layers");
        desired["layers"] = new JsonArray();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"Layer {LockedLayer} is locked, so an agent cannot unlock"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    // The applier writes only the members a desired document has, so omitting Layers leaves them, and
    // their locks, as they are.
    [Test]
    public void Apply_edit_keeps_a_locked_layer_when_a_full_document_omits_the_layers()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        desired.Remove("Layers");
        desired["Elements"]![0]![nameof(Element.Start)] = TimeSpan.FromSeconds(5).ToString("c");

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(element.Start.Value, Is.EqualTo(MediaTime.FromSeconds(5)));
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    // The diff names paths after the desired document's own keys, so "elements" yields $/elements, while
    // the case-insensitive document still applies as Elements.
    [Test]
    public void Apply_edit_rejects_edits_to_a_locked_element_under_a_differently_cased_elements_member()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        var rect = new RectShape { Name = { Value = "Box" } };
        locked.AddObject(rect);
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        JsonNode elements = desired["Elements"]!.DeepClone();
        desired.Remove("Elements");
        desired["elements"] = elements;
        elements[0]![nameof(CoreObject.Name)] = "Renamed";
        elements[0]![nameof(Element.Objects)] = new JsonArray();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({locked.Id.Value}) is locked"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(locked.Name.Value, Is.EqualTo("Title"));
            Assert.That(locked.Objects, Is.EqualTo(new[] { rect }));
        });
    }

    // Ids are matched as Guids, so another spelling still addresses the locked element.
    [TestCase("upper")]
    [TestCase("braced")]
    public void Apply_edit_rejects_an_edit_that_spells_the_id_of_a_locked_element_differently(string spelling)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        string id = spelling == "upper" ? locked.Id.Value.ToString().ToUpperInvariant() : locked.Id.Value.ToString("B");

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject
            {
                ["Elements"] = new JsonArray(new JsonObject { ["Id"] = id, [nameof(CoreObject.Name)] = "Renamed" })
            },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(locked.Name.Value, Is.EqualTo("Title"));
        });
    }

    // A copy under a new Id is not the locked element: the user's lock would be gone. A copy written without an Id takes a new
    // one when no sibling has its type and Name, so this one is renamed; one with the locked element's Name is the locked
    // element itself (see the next test).
    [TestCase("Elements")]
    [TestCase("elements")]
    public void Apply_edit_rejects_replacing_a_locked_element_with_a_copy_under_a_new_id(string member)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.AddObject(new RectShape { Name = { Value = "Box" } });
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        JsonObject copy = desired["Elements"]![0]!.DeepClone().AsObject();
        CollectionReconciler.RemoveIds(copy);
        copy["Name"] = "Title (copy)";
        desired.Remove("Elements");
        desired[member] = new JsonArray(copy);

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({locked.Id.Value}) is locked"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.Children, Is.EqualTo(new[] { locked }));
        });
    }

    // A script that rebuilds the scene writes the locked element without Ids too. Matched by its type and Name, with the objects
    // it holds, it is the locked element itself: written as it is, it is left alone; written with a change, it is refused.
    [Test]
    public void A_rebuild_without_ids_leaves_a_locked_element_alone_and_refuses_to_change_it()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.AddObject(new RectShape { Name = { Value = "Box" } });
        locked.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        CollectionReconciler.RemoveIds(desired["Elements"]![0]!.AsObject());
        JsonObject changed = desired.DeepClone().AsObject();
        changed["Elements"]![0]!["Objects"]![0]!["Width"] = 321;

        ToolResult<ApplyEditResponse> unchanged = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        string afterUnchanged = session.Documents.Read(scene).ToJsonString();
        ToolResult<ApplyEditResponse> refused = tools.ApplyEdit(desired: changed, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(unchanged.IsSuccess, Is.True, unchanged.Error?.Message);
            Assert.That(afterUnchanged, Is.EqualTo(before));
            Assert.That(refused.IsSuccess, Is.False);
            Assert.That(refused.Error?.Message, Does.Contain($"({locked.Id.Value}) is locked"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.Children, Is.EqualTo(new[] { locked }));
        });
    }

    // The locked element's serialized form must come back the same from the sandbox; transitions,
    // keyframes, brushes, effects and an object of a missing plugin type must not read as edits.
    [Test]
    public void Apply_edit_accepts_edits_beside_a_locked_element_with_rich_content()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.EnterTransition.Value = new CrossDissolveTransition();
        locked.ExitTransition.Value = new WipeTransition();
        var text = new TextBlock { Name = { Value = "Caption" }, Text = { Value = "Hello" } };
        var opacity = new KeyFrameAnimation<float>();
        opacity.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.Zero }, Value = { Value = 0 }, Easing = { Value = new LinearEasing() } }, out _);
        opacity.KeyFrames.Add(new KeyFrame<float> { KeyTime = { Value = MediaTime.FromSeconds(1) }, Value = { Value = 100 }, Easing = { Value = new SineEaseOut() } }, out _);
        text.Opacity.SetKeyFrameAnimation(opacity);
        locked.AddObject(text);
        var group = new TransformGroup();
        group.Children.Add(new RotationTransform { Rotation = { Value = 15 } });
        group.Children.Add((Transform)CoreSerializer.DeserializeFromJsonObject(
            new JsonObject
            {
                ["$type"] = "[Missing.Plugin]Missing.Namespace:MissingTransform",
                ["Id"] = Guid.NewGuid().ToString(),
            },
            typeof(Transform)));
        locked.AddObject(new RectShape
        {
            Name = { Value = "Box" },
            Fill = { Value = new SolidColorBrush(Colors.Orange) },
            Transform = { Value = group },
            FilterEffect = { Value = new Blur { Sigma = { Value = new Size(4, 4) } } },
        });
        locked.IsLocked.Value = true;
        Element other = AddElement(scene, "Other", zIndex: 1);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: ElementPatch(other, new JsonObject { [nameof(CoreObject.Name)] = "Renamed" }),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(other.Name.Value, Is.EqualTo("Renamed"));
        });
    }

    // The diff reports "islocked" or "zindex" under that spelling, while the applier reads the
    // case-insensitive document as IsLocked or ZIndex.
    [TestCase("desired", "islocked")]
    [TestCase("desired", "zindex")]
    [TestCase("replace", "islocked")]
    public void Apply_edit_refuses_to_unlock_a_layer_through_differently_cased_members(string shape, string member)
    {
        Scene scene = TestWorkspace.CreateScene();
        AddElement(scene, "Title", zIndex: 0);
        var layer = new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } };
        scene.Layers.Add(layer);
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        ToolResult<ApplyEditResponse> result;
        if (shape == "desired")
        {
            JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
            JsonObject layerJson = desired["Layers"]![0]!.AsObject();
            // The object ignores case, so this removes IsLocked or ZIndex before adding the new spelling.
            layerJson.Remove(member);
            layerJson[member] = member == "islocked" ? false : LockedLayer + 1;
            result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        }
        else
        {
            // $replace rebuilds the array from the patch's own objects, so the replacement keeps its
            // spelling and the case-insensitive lookup.
            JsonObject patch = AsMcpArgument(new JsonObject
            {
                ["Layers"] = new JsonArray(
                    new JsonObject { ["$replace"] = true },
                    new JsonObject { ["Id"] = layer.Id.Value.ToString(), ["zindex"] = LockedLayer, [member] = false })
            });
            result = tools.ApplyEdit(patch: patch, schemaVersion: SchemaVersion.Current);
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"Layer {LockedLayer} is locked, so an agent cannot unlock"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
            Assert.That(scene.IsLayerLocked(LockedLayer), Is.True);
        });
    }

    [Test]
    public void Apply_edit_rejects_moving_an_element_onto_a_locked_layer_through_a_differently_cased_member()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        scene.Layers.Add(new TimelineLayer { ZIndex = { Value = LockedLayer }, IsLocked = { Value = true } });
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = AsMcpArgument(session.Documents.Read(scene));
        JsonObject elementJson = desired["Elements"]![0]!.AsObject();
        elementJson.Remove("ZIndex");
        elementJson["zindex"] = LockedLayer;

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"Layer {LockedLayer} is locked"));
            Assert.That(element.ZIndex.Value, Is.Zero);
        });
    }

    // The diff skips $type: an Id-less replacement gets a fresh Id, and LumaColor and PartsSplitEffect
    // have the same members, so the plan has no change while the applier swaps the effect.
    [Test]
    public void Apply_edit_rejects_swapping_the_type_of_an_object_inside_a_locked_element()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element element = AddElement(scene, "Title", zIndex: 0);
        var rect = new RectShape { Name = { Value = "Box" } };
        rect.FilterEffect.Value = new LumaColor();
        element.AddObject(rect);
        element.IsLocked.Value = true;
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        JsonObject desired = session.Documents.Read(scene);
        JsonObject effect = desired["Elements"]![0]!["Objects"]![0]!["FilterEffect"]!.AsObject();
        effect.Remove("Id");
        effect["$type"] = IdentityHelper.WriteDiscriminator(typeof(PartsSplitEffect));

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({element.Id.Value}) is locked"));
            Assert.That(rect.FilterEffect.Value, Is.InstanceOf<LumaColor>());
        });
    }

    // As in the editor, a locked element keeps its group: it is not added to one, not taken out of
    // one, not added to a second group beside the one it keeps, and not left behind when a full
    // document drops Groups.
    [TestCase("add")]
    [TestCase("remove")]
    [TestCase("second")]
    [TestCase("drop")]
    public void Apply_edit_refuses_to_regroup_a_locked_element(string edit)
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        Element first = AddElement(scene, "First", zIndex: 1);
        Element second = AddElement(scene, "Second", zIndex: 2);
        if (edit != "add")
        {
            scene.Groups.Add(ImmutableHashSet.Create(locked.Id.Value, first.Id.Value, second.Id.Value));
        }

        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        ToolResult<ApplyEditResponse> result;
        if (edit == "drop")
        {
            JsonObject desired = session.Documents.Read(scene);
            desired.Remove("Groups");
            result = tools.ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        }
        else
        {
            JsonArray groups = edit switch
            {
                "add" => new JsonArray($"{locked.Id.Value}:{first.Id.Value}"),
                "remove" => new JsonArray($"{first.Id.Value}:{second.Id.Value}"),
                // Scene.Groups accepts an Id in two groups; the unchanged group stays the first match.
                _ => new JsonArray($"{locked.Id.Value}:{first.Id.Value}:{second.Id.Value}", $"{locked.Id.Value}:{first.Id.Value}"),
            };
            result = tools.ApplyEdit(
                patch: new JsonObject { ["Groups"] = groups },
                schemaVersion: SchemaVersion.Current);
        }

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain($"({locked.Id.Value}) is locked, so an agent cannot add it to a group"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
        });
    }

    // Only a corrupted project puts an element in two groups, and then the groups before and after the
    // edit cannot be matched: one group could disappear while the other still holds the element.
    [Test]
    public void Apply_edit_refuses_edits_while_a_locked_element_is_in_overlapping_groups()
    {
        Scene scene = TestWorkspace.CreateScene();
        Element locked = AddElement(scene, "Title", zIndex: 0);
        locked.IsLocked.Value = true;
        Element first = AddElement(scene, "First", zIndex: 1);
        Element second = AddElement(scene, "Second", zIndex: 2);
        scene.Groups.Add(ImmutableHashSet.Create(locked.Id.Value, first.Id.Value));
        scene.Groups.Add(ImmutableHashSet.Create(locked.Id.Value, first.Id.Value, second.Id.Value));
        using var session = new AgentToolkitTestSession(scene);
        EditTools tools = session.CreateEditTools();
        string before = session.Documents.Read(scene).ToJsonString();

        ToolResult<ApplyEditResponse> result = tools.ApplyEdit(
            patch: new JsonObject { ["Groups"] = new JsonArray($"{locked.Id.Value}:{first.Id.Value}") },
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Message, Does.Contain("is in more than one group"));
            Assert.That(result.Error.Hint, Does.Contain("overlapping groups"));
            Assert.That(session.Documents.Read(scene).ToJsonString(), Is.EqualTo(before));
        });
    }

    // Other members may leave a locked element's group, and deleting the last of them dissolves it,
    // as in the editor.
