using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tests.NodeGraphs;
using Beutl.AgentToolkit.Tools;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.NodeGraph;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Beutl.AgentToolkit.Tests.Tools;

public sealed class ToolJsonFilePathsTests
{
    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUp() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void TearDown() => _library.Dispose();

    [Test]
    public void Read_document_writes_full_scene_to_output_path_and_omits_inline_document()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "日本語シーン")
        {
            Duration = { Value = MediaTime.FromSeconds(3) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene"))
        };
        var element = new Element
        {
            Name = { Value = "タイトル" },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(dir, "title.belm"))
        };
        element.AddObject(new TextBlock { Text = { Value = "こんにちは" } });
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        var query = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);

        string outputPath = Path.Combine(dir, "nested", "document.json");
        ToolResult<ReadDocumentResponse> written = query.ReadDocument(outputPath: outputPath);
        ToolResult<ReadDocumentResponse> inline = query.ReadDocument();

        Assert.That(written.IsSuccess, Is.True, written.Error?.Message);
        Assert.That(inline.IsSuccess, Is.True, inline.Error?.Message);

        ReadDocumentResponse response = written.Value!;
        string raw = File.ReadAllText(response.OutputPath!, Encoding.UTF8);
        JsonObject? parsed = JsonNode.Parse(raw)?.AsObject();

        Assert.Multiple(() =>
        {
            Assert.That(response.Document, Is.Null);
            Assert.That(response.SchemaVersion, Is.EqualTo(SchemaVersion.Current));
            Assert.That(response.OutputPath, Is.Not.Null);
            Assert.That(File.Exists(response.OutputPath!), Is.True);
            Assert.That(response.ByteCount, Is.EqualTo(Encoding.UTF8.GetByteCount(raw)));
            Assert.That(raw, Does.Contain("こんにちは"));
            Assert.That(JsonNode.DeepEquals(parsed, inline.Value!.Document), Is.True);
        });

        string serialized = JsonSerializer.Serialize(written, JsonSerializerOptions.Web);
        JsonObject envelope = JsonNode.Parse(serialized)!.AsObject();
        JsonObject value = envelope["value"]!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(value.ContainsKey("document"), Is.False);
            Assert.That(value["outputPath"]!.GetValue<string>(), Is.EqualTo(response.OutputPath));
            Assert.That(value["byteCount"]!.GetValue<long>(), Is.EqualTo(response.ByteCount));
        });
    }

    [Test]
    public void Read_document_output_path_supports_root_id_and_enforces_overwrite_guard()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "Scene") { Uri = new Uri(Path.Combine(dir, "Scene.scene")) };
        var element = new Element
        {
            Name = { Value = "target" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "target.belm"))
        };
        element.AddObject(new TextBlock { Text = { Value = "Scoped" } });
        scene.Children.Add(element);
        scene.Children.Add(new Element
        {
            Name = { Value = "sibling" },
            Length = { Value = MediaTime.FromSeconds(1) },
            Uri = new Uri(Path.Combine(dir, "sibling.belm"))
        });

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        var query = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);

        string outputPath = Path.Combine(dir, "element.json");
        File.WriteAllText(outputPath, "existing", Encoding.UTF8);

        ToolResult<ReadDocumentResponse> blocked = query.ReadDocument(
            rootId: element.Id.Value.ToString(),
            outputPath: outputPath);
        Assert.Multiple(() =>
        {
            Assert.That(blocked.IsSuccess, Is.False);
            Assert.That(blocked.Error!.Code, Is.EqualTo(ErrorCode.DestructiveIntent));
            Assert.That(File.ReadAllText(outputPath, Encoding.UTF8), Is.EqualTo("existing"));
        });

        ToolResult<ReadDocumentResponse> overwritten = query.ReadDocument(
            rootId: element.Id.Value.ToString(),
            outputPath: outputPath,
            confirmOverwrite: true);
        Assert.That(overwritten.IsSuccess, Is.True, overwritten.Error?.Message);
        JsonObject parsed = JsonNode.Parse(File.ReadAllText(outputPath, Encoding.UTF8))!.AsObject();
        Assert.Multiple(() =>
        {
            Assert.That(parsed["Id"]!.GetValue<string>(), Is.EqualTo(element.Id.Value.ToString()));
            Assert.That(parsed.ToJsonString(), Does.Not.Contain("sibling"));
        });
    }

    [Test]
    public void Read_document_with_unknown_root_id_does_not_create_output_file()
    {
        string dir = TestWorkspace.CreateDirectory();
        using var session = new AgentToolkitTestSession(new Scene(640, 360, "Scene"));
        var query = new QueryTools(session.CreateManager(), new SchemaGenerator(_library), TestFonts.Manager);
        string outputPath = Path.Combine(dir, "uncreated", "doc.json");

        ToolResult<ReadDocumentResponse> result = query.ReadDocument(
            rootId: Guid.NewGuid().ToString(),
            outputPath: outputPath);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.StaleHandle));
            Assert.That(File.Exists(outputPath), Is.False);
            Assert.That(Directory.Exists(Path.GetDirectoryName(outputPath)!), Is.False);
        });
    }

    [Test]
    public void Read_document_rejects_relative_or_directory_output_path()
    {
        string dir = TestWorkspace.CreateDirectory();
        using var session = new AgentToolkitTestSession(new Scene(640, 360, "Scene"));
        var query = new QueryTools(session.CreateManager(), new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<ReadDocumentResponse> relative = query.ReadDocument(outputPath: "relative.json");
        ToolResult<ReadDocumentResponse> directory = query.ReadDocument(outputPath: dir);

        Assert.Multiple(() =>
        {
            Assert.That(relative.IsSuccess, Is.False);
            Assert.That(relative.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(directory.IsSuccess, Is.False);
            Assert.That(directory.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [Test]
    public void Apply_edit_patch_path_applies_atomically_with_single_undo_and_handles_utf8_bom()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "Scene")
        {
            Duration = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene"))
        };
        using var session = new AgentToolkitTestSession(scene);
        EditTools edits = session.CreateEditTools();
        int undoBefore = session.History.UndoCount;

        string patchPath = Path.Combine(dir, "patch.json");
        var patch = new JsonObject
        {
            ["Elements"] = new JsonArray(
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                    ["Name"] = "FromFile1",
                    ["Start"] = "00:00:00",
                    ["Length"] = "00:00:02",
                    ["ZIndex"] = 0,
                    ["Objects"] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                            ["Text"] = "Hello 1"
                        })
                },
                new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(Element)),
                    ["Name"] = "FromFile2",
                    ["Start"] = "00:00:02",
                    ["Length"] = "00:00:02",
                    ["ZIndex"] = 0,
                    ["Objects"] = new JsonArray(
                        new JsonObject
                        {
                            ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                            ["Text"] = "Hello 2"
                        })
                })
        };
        File.WriteAllText(patchPath, patch.ToJsonString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        ToolResult<ApplyEditResponse> result = edits.ApplyEdit(
            patchPath: patchPath,
            schemaVersion: SchemaVersion.Current);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Valid, Is.True);
            Assert.That(scene.Children, Has.Count.EqualTo(2));
            Assert.That(scene.Children.Select(e => e.Name.Value), Is.EquivalentTo(new[] { "FromFile1", "FromFile2" }));
            Assert.That(session.History.UndoCount, Is.EqualTo(undoBefore + 1));
        });

        Assert.That(session.History.Undo(), Is.True);
        Assert.That(scene.Children, Is.Empty);
        Assert.That(session.History.Redo(), Is.True);
        Assert.That(scene.Children, Has.Count.EqualTo(2));
    }

    [Test]
    public void Apply_edit_desired_path_round_trips_read_document_output_file()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "Original")
        {
            Duration = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene"))
        };
        var element = new Element
        {
            Name = { Value = "Before" },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(dir, "el.belm"))
        };
        scene.Children.Add(element);

        using var session = new AgentToolkitTestSession(scene);
        AgentSessionManager manager = session.CreateManager();
        var query = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);
        var edits = new EditTools(manager);

        string docPath = Path.Combine(dir, "scene.json");
        ToolResult<ReadDocumentResponse> read = query.ReadDocument(outputPath: docPath);
        Assert.That(read.IsSuccess, Is.True, read.Error?.Message);

        JsonObject desired = JsonNode.Parse(File.ReadAllText(docPath, Encoding.UTF8))!.AsObject();
        desired["Elements"]![0]!["Name"] = "After";
        string desiredPath = Path.Combine(dir, "desired.json");
        File.WriteAllText(desiredPath, desired.ToJsonString(), Encoding.UTF8);

        ToolResult<ApplyEditResponse> applied = edits.ApplyEdit(desiredPath: desiredPath);

        Assert.That(applied.IsSuccess, Is.True, applied.Error?.Message);
        Assert.That(scene.Children.Single().Name.Value, Is.EqualTo("After"));
    }

    [Test]
    public void Apply_edit_patch_path_still_enforces_element_locks()
    {
        string dir = TestWorkspace.CreateDirectory();
        var scene = new Scene(640, 360, "Scene")
        {
            Duration = { Value = MediaTime.FromSeconds(5) },
            Uri = new Uri(Path.Combine(dir, "Scene.scene"))
        };
        var locked = new Element
        {
            Name = { Value = "Locked" },
            IsLocked = { Value = true },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(dir, "locked.belm"))
        };
        scene.Children.Add(locked);

        using var session = new AgentToolkitTestSession(scene);
        EditTools edits = session.CreateEditTools();

        string patchPath = Path.Combine(dir, "unlock.json");
        var patch = new JsonObject
        {
