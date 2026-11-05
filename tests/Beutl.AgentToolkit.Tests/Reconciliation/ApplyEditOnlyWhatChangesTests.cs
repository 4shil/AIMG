using System.Collections.Immutable;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Editor;
using Beutl.Editor.Operations;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics.Shapes;
using Beutl.IO;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Serialization;

namespace Beutl.AgentToolkit.Tests.Reconciliation;

// #5829: a merge patch that changes one property of one Element reaches the applier as a whole document. The groups, the
// expressions and the values of an extension's types that the document holds as they already are must stay as they
// are, so the undo entry holds the edit and nothing else, and no file of an Element that nobody edited is saved.
public sealed class ApplyEditOnlyWhatChangesTests
{
    // Like the character file of an extension (PsdTachie's TachieFileSource): a class that has no value equality and is
    // saved as a text, so reading the text again gives a new object that equals the old one.
    [JsonConverter(typeof(FileSourceJsonConverter))]
    public sealed class CharacterFile : IFileSource, INotifyEdited
    {
        private Uri? _uri;

        public CharacterFile()
        {
        }

        public CharacterFile(Uri uri) => ReadFrom(uri);

        public Uri Uri => _uri ?? throw new InvalidOperationException("No character file has been selected.");

        public event EventHandler? Edited;

        public void ReadFrom(Uri uri)
        {
            _uri = uri;
            Edited?.Invoke(this, EventArgs.Empty);
        }
    }

    // Like the lip-sync expressions of an extension (Voice's): a class of its own that is saved with its members and a
    // $type, over the expression it replaced.
    public sealed class LinkedOffsetExpression : IExpression<MediaTime>
    {
        public Guid GroupId { get; init; }

        public JsonNode? PreviousExpression { get; init; }

        [JsonIgnore]
        public string ExpressionString => "linked offset";

        public bool Validate(out string? error)
        {
            error = null;
            return true;
        }

        public MediaTime Evaluate(ExpressionContext context) => MediaTime.Zero;
    }

    // Like PsdTachie's drawable: a character file that is a value, and an offset that an extension's expression fills.
    [SuppressResourceClassGeneration]
    public sealed class CharacterHolder : EngineObject
    {
        public CharacterHolder() => ScanProperties<CharacterHolder>();

        public IExpressionProperty<CharacterFile?> Source { get; } = Property.CreateExpression<CharacterFile?>();

        public IExpressionProperty<MediaTime> LipSyncOffset { get; } = Property.CreateExpression(MediaTime.Zero);
    }

    // A scene of the kinds the issue names: two groups, an element whose properties have expressions, and an element that
    // holds a value of an extension's type with an extension's expression on another property.
    private sealed class Fixture
    {
        public required Scene Scene { get; init; }

        public required Element[] Plain { get; init; }

        public required RectShape[] Rects { get; init; }

        public required Element Character { get; init; }

        public required CharacterHolder Holder { get; init; }

        public required Element Unrelated { get; init; }

        public required ImmutableHashSet<Guid>[] Groups { get; init; }

        public required CharacterFile File { get; init; }

        public IEnumerable<Element> Elements => Scene.Children;
    }

    private static Fixture CreateFixture(Scene? existing = null)
    {
        Scene scene = existing ?? TestWorkspace.CreateScene();
        string directory = Path.GetDirectoryName(scene.Uri!.LocalPath)!;

        var plain = new Element[4];
        var rects = new RectShape[4];
        for (int i = 0; i < plain.Length; i++)
        {
            plain[i] = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(i * 2), MediaTime.FromSeconds(1), $"plain{i}.belm");
            plain[i].Name.Value = $"plain{i}";
            plain[i].ZIndex.Value = i;
            rects[i] = new RectShape { Name = { Value = $"rect{i}" } };
            plain[i].AddObject(rects[i]);
        }

        // Expressions of the kinds Beutl has: a reference to another object's property, and a script.
        rects[0].Width.Expression = Expression.CreateReference<float>(rects[1].Id.Value, nameof(RectShape.Width));
        rects[0].Opacity.Expression = Expression.Create<float>("50");

        Element character = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(8), MediaTime.FromSeconds(1), "character.belm");
        character.Name.Value = "character";
        character.ZIndex.Value = 4;
        var holder = new CharacterHolder { Name = { Value = "holder" } };
        var file = new CharacterFile(new Uri(Path.Combine(directory, "character.psd")));
        holder.Source.Value = file;
        holder.LipSyncOffset.Expression = new LinkedOffsetExpression { GroupId = Guid.NewGuid(), PreviousExpression = JsonValue.Create("1 + 1") };
        character.AddObject(holder);

        Element unrelated = TestWorkspace.AddElement(scene, MediaTime.FromSeconds(10), MediaTime.FromSeconds(1), "unrelated.belm");
        unrelated.Name.Value = "unrelated";
        unrelated.ZIndex.Value = 5;
        unrelated.AddObject(new RectShape { Name = { Value = "unrelated rect" } });

        ImmutableHashSet<Guid>[] groups =
        [
            ImmutableHashSet.Create(plain[0].Id.Value, plain[1].Id.Value),
            ImmutableHashSet.Create(plain[2].Id.Value, plain[3].Id.Value),
        ];
        foreach (ImmutableHashSet<Guid> group in groups)
        {
            scene.Groups.Add(group);
        }

        return new Fixture
        {
            Scene = scene,
            Plain = plain,
            Rects = rects,
            Character = character,
            Holder = holder,
            Unrelated = unrelated,
            Groups = groups,
            File = file,
        };
    }

    private static JsonObject AccentColorPatch(Element element, Color color) => new()
    {
        ["Elements"] = new JsonArray(new JsonObject
        {
            [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
            [nameof(Element.AccentColor)] = CoreSerializer.SerializeToJsonNode(color)
        })
    };

    // A patch of one object of an element.
    private static JsonObject ObjectPatch(Element element, EngineObject target, JsonObject properties)
    {
        properties[nameof(CoreObject.Id)] = target.Id.Value.ToString();
        return new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                [nameof(CoreObject.Id)] = element.Id.Value.ToString(),
                [nameof(Element.Objects)] = new JsonArray(properties)
            })
        };
    }

    // A reference expression as an agent sends it: parsed from text, as the ids of a document are.
    private static JsonNode ReferenceNode(RectShape target, string propertyPath)
        => JsonNode.Parse($$"""{"ObjectId":"{{target.Id.Value}}","PropertyPath":"{{propertyPath}}"}""")!;

    private static JsonObject GroupsPatch(params string[] groups) => new()
    {
        ["Groups"] = new JsonArray([.. groups.Select(group => (JsonNode?)JsonValue.Create(group))])
    };

    private static string GroupText(params Element[] elements) => string.Join(':', elements.Select(element => element.Id.Value));

    // The object of the document with the Id, wherever it is in it.
    private static JsonObject FindById(JsonNode? node, Guid id)
    {
        return Find(node, id) ?? throw new InvalidOperationException($"{id} is not in the document.");

        static JsonObject? Find(JsonNode? node, Guid id)
        {
            switch (node)
            {
                case JsonObject obj:
                    if (obj[nameof(CoreObject.Id)]?.GetValue<string>() == id.ToString())
                    {
                        return obj;
                    }

                    return obj.Select(pair => Find(pair.Value, id)).FirstOrDefault(found => found is not null);
                case JsonArray array:
                    return array.Select(item => Find(item, id)).FirstOrDefault(found => found is not null);
                default:
                    return null;
            }
        }
    }

    // What read_history reports for the newest undo entry.
    private static async Task<HistoryEntrySummary> ReadLastEntry(AgentToolkitTestSession session)
    {
        var history = new HistoryTools(session.CreateManager());
        ToolResult<HistoryStateResponse> state = await history.ReadHistory(limit: 1, includeChanges: true);
        Assert.That(state.IsSuccess, Is.True, state.Error?.Message);
        return state.Value!.Entries!.Single();
    }

    // The operations of the newest undo entry by kind and path.
    private static string[] DescribeOperations(HistoryTransaction? transaction)
    {
        return
        [
            .. transaction?.Operations.Select(operation =>
            {
                string kind = operation.GetType().Name.Split('`')[0].Replace("Operation", string.Empty);
                return operation is IPropertyPathProvider provider ? $"{kind} {provider.PropertyPath}" : kind;
            }) ?? []
        ];
    }

    // What is recorded by the edit, as the instances before it, so a test can tell a new, equal object from the old one.
    private sealed class Held(Fixture fixture)
    {
        private readonly ImmutableHashSet<Guid>[] _groups = [.. fixture.Scene.Groups];
        private readonly IExpression<float>? _width = fixture.Rects[0].Width.Expression;
        private readonly IExpression<float>? _opacity = fixture.Rects[0].Opacity.Expression;
        private readonly IExpression<MediaTime>? _offset = fixture.Holder.LipSyncOffset.Expression;
        private readonly CharacterFile? _source = fixture.Holder.Source.Value;

        public int GroupChanges { get; private set; }

        public int ExpressionChanges { get; private set; }

        public int ValueChanges { get; private set; }

        public void Watch()
        {
            fixture.Scene.Groups.CollectionChanged += (_, _) => GroupChanges++;
            fixture.Rects[0].Width.ExpressionChanged += _ => ExpressionChanges++;
            fixture.Rects[0].Opacity.ExpressionChanged += _ => ExpressionChanges++;
            fixture.Holder.LipSyncOffset.ExpressionChanged += _ => ExpressionChanges++;
            fixture.Holder.Source.ValueChanged += (_, _) => ValueChanges++;
        }

        public void AssertGroupsKept()
        {
            Assert.That(fixture.Scene.Groups, Has.Count.EqualTo(_groups.Length));
            for (int i = 0; i < _groups.Length; i++)
            {
                Assert.That(fixture.Scene.Groups[i], Is.SameAs(_groups[i]), $"Group {i} was replaced.");
            }
        }

        public void AssertExpressionsKept()
        {
            Assert.That(fixture.Rects[0].Width.Expression, Is.SameAs(_width), "Width.Expression was replaced.");
            Assert.That(fixture.Rects[0].Opacity.Expression, Is.SameAs(_opacity), "Opacity.Expression was replaced.");
            Assert.That(fixture.Holder.LipSyncOffset.Expression, Is.SameAs(_offset), "LipSyncOffset.Expression was replaced.");
        }

        public void AssertValueKept()
        {
            Assert.That(fixture.Holder.Source.Value, Is.SameAs(_source), "Source was replaced.");
        }
    }

    // The issue's edit: one property of one element that has nothing to do with the groups, the expressions or the character.
    [TestCase(false)]
    [TestCase(true)]
    public async Task An_edit_of_one_property_records_that_property_alone(bool fullDocument)
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);
        Color original = fixture.Unrelated.AccentColor.Value;

        ToolResult<ApplyEditResponse> result;
        if (fullDocument)
        {
            // As an agent sends it: the text of the document it read, with the one value changed.
            var desired = (JsonObject)JsonNode.Parse(session.Documents.Read(fixture.Scene).ToJsonString())!;
            FindById(desired, fixture.Unrelated.Id.Value)[nameof(Element.AccentColor)] = "Coral";
            result = session.CreateEditTools().ApplyEdit(desired: desired, schemaVersion: SchemaVersion.Current);
        }
        else
        {
            result = session.CreateEditTools().ApplyEdit(
                patch: AccentColorPatch(fixture.Unrelated, Colors.Coral),
                schemaVersion: SchemaVersion.Current);
        }

        HistoryEntrySummary entry = await ReadLastEntry(session);
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(entry.OperationCount, Is.EqualTo(1));
            Assert.That(entry.Changes, Has.Count.EqualTo(1));
            Assert.That(entry.Changes![0].Property, Is.EqualTo(nameof(Element.AccentColor)));
            Assert.That(entry.Changes[0].TargetId, Is.EqualTo(fixture.Unrelated.Id.Value.ToString()));
            Assert.That(DescribeOperations(session.History.PeekUndo()), Is.EqualTo(new[] { "UpdatePropertyValue Children.AccentColor" }));
            Assert.That(fixture.Unrelated.AccentColor.Value, Is.EqualTo(Colors.Coral));
            Assert.That(held.GroupChanges, Is.Zero, "Scene.Groups changed.");
            Assert.That(held.ExpressionChanges, Is.Zero, "An expression was set.");
            Assert.That(held.ValueChanges, Is.Zero, "Source was set.");
            held.AssertGroupsKept();
            held.AssertExpressionsKept();
            held.AssertValueKept();
        });

        // Undo and redo move that one property, and the rest stays as it was.
        Assert.That(session.History.Undo(), Is.True);
        Assert.That(fixture.Unrelated.AccentColor.Value, Is.EqualTo(original));
        Assert.That(session.History.Redo(), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(fixture.Unrelated.AccentColor.Value, Is.EqualTo(Colors.Coral));
            Assert.That(held.GroupChanges, Is.Zero);
            Assert.That(held.ExpressionChanges, Is.Zero);
            Assert.That(held.ValueChanges, Is.Zero);
            held.AssertGroupsKept();
            held.AssertExpressionsKept();
            held.AssertValueKept();
        });
    }

    [Test]
    public void A_document_that_holds_everything_as_it_is_records_nothing()
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(
            desired: (JsonObject)JsonNode.Parse(session.Documents.Read(fixture.Scene).ToJsonString())!,
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value?.ChangeCount, Is.Zero);
            Assert.That(DescribeOperations(session.History.PeekUndo()), Is.Empty);
            Assert.That(held.GroupChanges, Is.Zero);
            Assert.That(held.ExpressionChanges, Is.Zero);
            Assert.That(held.ValueChanges, Is.Zero);
            held.AssertGroupsKept();
            held.AssertExpressionsKept();
            held.AssertValueKept();
        });
    }

    // One test for each of the three, so a fix of one that is taken back fails its own test.
    [Test]
    public void An_unchanged_group_is_not_applied_again()
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
        using var session = new AgentToolkitTestSession(fixture.Scene);

        ToolResult<ApplyEditResponse> result = session.CreateEditTools().ApplyEdit(
            patch: AccentColorPatch(fixture.Unrelated, Colors.Coral),
            schemaVersion: SchemaVersion.Current);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(held.GroupChanges, Is.Zero, "Scene.Groups changed.");
            Assert.That(
                DescribeOperations(session.History.PeekUndo()).Where(operation => operation.EndsWith(" Groups")),
                Is.Empty);
            held.AssertGroupsKept();
        });
    }

    [Test]
    public void An_unchanged_expression_is_not_applied_again()
    {
        Fixture fixture = CreateFixture();
        var held = new Held(fixture);
        held.Watch();
