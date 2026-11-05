using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Animation;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.Media.Html;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Serialization;
using Beutl.Services;

namespace Beutl.AgentToolkit.Tests.Tools;

/// <summary>
/// A page that an agent places has a variable for each declaration in its data-composition-variables, as a page that a person adds has:
/// the HtmlClip that apply_edit adds, or gives another Source, gets the ones that it has none for, in the step of history of the edit.
/// </summary>
[TestFixture]
public sealed class HtmlPageVariablesTests
{
    private const string Page = """
        <!doctype html>
        <html data-composition-variables='[
          {"id":"title","type":"string","label":"Title","default":"Hello"},
          {"id":"size","type":"number","label":"Size","default":48},
          {"id":"accent","type":"color","label":"Accent","default":"#112233"},
          {"id":"show","type":"boolean","label":"Show","default":true},
          {"id":"theme","type":"enum","label":"Theme","default":"dark"}
        ]'>
        <body><h1>Card</h1></body>
        </html>
        """;

    // Another page: it declares title and size (with another type) and headline, and not the rest.
    private const string SecondPage = """
        <!doctype html>
        <html data-composition-variables='[
          {"id":"title","type":"string","default":"Second"},
          {"id":"size","type":"string","default":"large"},
          {"id":"headline","type":"string","default":"News"}
        ]'>
        <body></body>
        </html>
        """;

    private static readonly string[] s_declared = ["title", "size", "accent", "show", "theme"];

    private static readonly string[] s_defaults =
        ["title=text Hello", "size=number 48", "accent=color #ff112233", "show=boolean True", "theme=text dark"];

    private string _root = null!;
    private string _page = null!;
    private string _second = null!;
    private FileSessionSource _source = null!;
    private AgentSessionManager _manager = null!;
    private FileEditingSession _session = null!;

    [SetUp]
    public void SetUp()
    {
        _root = TestWorkspace.CreateDirectory();
        _page = Path.Combine(_root, "card.html");
        _second = Path.Combine(_root, "second.html");
        File.WriteAllText(_page, Page);
        File.WriteAllText(_second, SecondPage);
        _source = new FileSessionSource(TestFonts.Manager);
        _session = TestWorkspace.CreateFileSession(_source, new ProjectCreateOptions(
            Path.Combine(_root, "demo.bep"), 640, 360, new Rational(30), TimeSpan.FromSeconds(10)));
        _manager = new AgentSessionManager();
        _manager.UseSource(_source);
    }

    [TearDown]
    public void TearDown() => _source.Dispose();

    [Test]
    public void An_added_page_has_a_variable_for_each_declaration_at_its_default()
    {
        ToolResult<ApplyEditResponse> result = Add(_page);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(Describe(Clip()), Is.EqualTo(s_defaults));
    }

    [Test]
    public void The_answer_names_the_variables_it_made_and_stays_in_full()
    {
        ToolResult<ApplyEditResponse> result = Add(_page);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ApplyEditResponse response = result.Value!;
        HtmlClip clip = Clip();
        AppliedEntityId[] variables = [.. response.CreatedIds.Where(created => created.Path.Contains("/Variables[", StringComparison.Ordinal))];
        using (Assert.EnterMultipleScope())
        {
            Assert.That(variables.Select(created => created.Name), Is.EqualTo(s_declared));
            Assert.That(variables.Select(created => created.Id), Is.EqualTo(clip.Variables.Select(v => v.Id.Value.ToString())));
            Assert.That(variables[0].Path, Is.EqualTo(
                $"$/Elements[Id={PlacedElement().Id.Value}]/Objects[Id={clip.Id.Value}]/Variables[Id={variables[0].Id}]"));
            Assert.That(variables[0].Type, Does.EndWith(":HtmlTextVariable"));
            // Told as what the edit inserted: no change of its own, and the Element it wrote is the one that holds them.
            Assert.That(response.Operations, Is.EquivalentTo(new Dictionary<string, int> { ["insert-child"] = 1 }));
            JsonObject written = InsertedClip(response);
            Assert.That(((JsonArray)written[nameof(HtmlClip.Variables)]!).Select(v => v!["Name"]!.GetValue<string>()), Is.EqualTo(s_declared));
            Assert.That(response.Hint, Is.Null, "the answer to adding one page is still the full one");
        }
    }

    [Test]
    public void The_quiet_answer_names_them_too()
    {
        ToolResult<ApplyEditResponse> result = Add(_page, quiet: true);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(
            result.Value!.CreatedIds.Where(created => created.Path.Contains("/Variables[", StringComparison.Ordinal)).Select(created => created.Name),
            Is.EqualTo(s_declared));
    }

    [Test]
    public void A_variable_that_the_edit_gives_keeps_its_value_animation_expression_and_link()
    {
        Guid holder = Guid.NewGuid();
        var patch = new JsonObject
        {
            [nameof(Scene.Inputs)] = new JsonArray(new JsonObject
            {
                ["Name"] = "Accent",
                [nameof(SceneInput.Holder)] = new JsonObject
                {
                    ["$type"] = IdentityHelper.WriteDiscriminator(typeof(TextBlock)),
                    ["Id"] = holder.ToString(),
                    [nameof(TextBlock.Text)] = "From the input",
                },
                [nameof(SceneInput.PropertyNames)] = new JsonArray(nameof(TextBlock.Text)),
            }),
            ["Elements"] = new JsonArray(PageElement(_page, variables:
            [
                Variable(typeof(HtmlTextVariable), "title", extra: new JsonObject
                {
                    ["Expressions"] = new JsonObject
                    {
                        [nameof(HtmlTextVariable.Value)] = new JsonObject
                        {
                            ["ObjectId"] = holder.ToString(),
                            ["PropertyPath"] = nameof(TextBlock.Text),
                        },
                    },
                }),
                Variable(typeof(HtmlNumberVariable), "size", 12, new JsonObject
                {
                    ["Animations"] = new JsonObject
                    {
                        [nameof(HtmlNumberVariable.Value)] = new JsonObject
                        {
                            ["$kf"] = new JsonArray(new JsonArray(0, 10), new JsonArray(2, 50)),
                        },
                    },
                }),
                Variable(typeof(HtmlColorVariable), "accent", "#ff445566"),
                Variable(typeof(HtmlBooleanVariable), "show", true, new JsonObject
                {
                    ["Expressions"] = new JsonObject { [nameof(HtmlBooleanVariable.Value)] = "false" },
                }),
            ])),
        };

        ToolResult<ApplyEditResponse> result = Apply(patch);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlClip clip = Clip();
        var title = (HtmlTextVariable)clip.Variables.Single(v => v.Name.Value == "title");
        var size = (HtmlNumberVariable)clip.Variables.Single(v => v.Name.Value == "size");
        var accent = (HtmlColorVariable)clip.Variables.Single(v => v.Name.Value == "accent");
        var show = (HtmlBooleanVariable)clip.Variables.Single(v => v.Name.Value == "show");
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Variables.Select(v => v.Name.Value), Is.EquivalentTo(s_declared), "no second one for a name that was given");
            Assert.That(title.Value.Evaluate(new EvaluationContext(MediaTime.Zero)), Is.EqualTo("From the input"));
            Assert.That(title.Value.Expression, Is.InstanceOf<IReferenceExpression>());
            Assert.That(size.Value.Expression, Is.InstanceOf<IPropertyAnimation<float>>());
            Assert.That(size.Value.Evaluate(new EvaluationContext(MediaTime.FromSeconds(2))), Is.EqualTo(50f).Within(1e-3f));
            Assert.That(accent.Value.Value.ToString(), Is.EqualTo("#ff445566"));
            Assert.That(show.Value.Expression, Is.InstanceOf<StringExpression<bool>>());
            Assert.That(clip.Variables.Single(v => v.Name.Value == "theme"), Is.InstanceOf<HtmlTextVariable>(), "the rest are made");
        }
    }

    [Test]
    public void A_variable_given_with_another_type_than_the_declared_one_is_kept_as_given()
    {
        ToolResult<ApplyEditResponse> result = Add(_page, [Variable(typeof(HtmlTextVariable), "size", "big")]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        HtmlClip clip = Clip();
        Assert.That(Describe(clip), Is.EquivalentTo(new[]
        {
            "size=text big", "title=text Hello", "accent=color #ff112233", "show=boolean True", "theme=text dark"
        }));
    }

    [Test]
    public void A_variable_that_the_page_does_not_declare_stays()
    {
        ToolResult<ApplyEditResponse> result = Add(_page, [Variable(typeof(HtmlTextVariable), "ghost", "boo")]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(Describe(Clip()), Is.EquivalentTo(s_defaults.Append("ghost=text boo")));
    }

    [TestCase("missing.html")]
    [TestCase("folder-without-a-page")]
    [TestCase("folder-whose-page-is-a-folder")]
    public void A_page_that_is_missing_or_cannot_be_read_changes_nothing_and_fails_nothing(string name)
    {
        string path = Path.Combine(_root, name);
        if (name == "folder-without-a-page")
        {
            Directory.CreateDirectory(path);
        }
        else if (name == "folder-whose-page-is-a-folder")
        {
            Directory.CreateDirectory(Path.Combine(path, "index.html"));
        }

        ToolResult<ApplyEditResponse> result = Add(path, [Variable(typeof(HtmlTextVariable), "title", "Mine")]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(Describe(Clip()), Is.EqualTo(new[] { "title=text Mine" }));
    }

    [Test]
    public void A_file_that_cannot_be_read_changes_nothing_and_fails_nothing()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Ignore("A file mode takes reading away on Unix only.");
            return;
        }

        File.SetUnixFileMode(_page, UnixFileMode.None);
        try
        {
            try
            {
                _ = File.ReadAllText(_page);
                Assert.Ignore("This user reads a file whose mode forbids it, as root does.");
            }
            catch (UnauthorizedAccessException)
            {
            }

            ToolResult<ApplyEditResponse> result = Add(_page);

            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(Clip().Variables, Is.Empty);
        }
        finally
        {
            File.SetUnixFileMode(_page, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Test]
    public void Adding_the_page_is_one_step_of_history_with_its_variables()
    {
        int steps = _session.History.UndoCount;
        Add(_page);
        Guid[] ids = [.. Clip().Variables.Select(v => v.Id.Value)];

        Assert.That(_session.History.UndoCount, Is.EqualTo(steps + 1), "one step for the page and its variables");
        Assert.That(_session.History.Undo(), Is.True);
        Assert.That(_session.Scene.Children, Is.Empty);
        Assert.That(_session.History.Redo(), Is.True);
        Assert.That(Clip().Variables.Select(v => v.Id.Value), Is.EqualTo(ids));
        Assert.That(Describe(Clip()), Is.EqualTo(s_defaults));
    }

    [Test]
    public void Giving_another_source_adds_the_declarations_of_the_new_page_and_keeps_the_rest()
    {
        Add(_page);
        HtmlClip clip = Clip();
        Dictionary<string, Guid> before = clip.Variables.ToDictionary(v => v.Name.Value, v => v.Id.Value);

        ToolResult<ApplyEditResponse> result = SetSource(clip, _second);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            // "title" keeps its value, "size" gives way to the type that the new page declares, "headline" is new, and what the new page
            // does not declare stays.
            Assert.That(Describe(clip), Is.EquivalentTo(new[]
            {
                "title=text Hello", "size=text large", "headline=text News", "accent=color #ff112233", "show=boolean True", "theme=text dark"
            }));
            foreach (string name in new[] { "title", "accent", "show", "theme" })
            {
                Assert.That(clip.Variables.Single(v => v.Name.Value == name).Id.Value, Is.EqualTo(before[name]), name);
            }
        }
    }

    [Test]
    public void The_answer_to_another_source_tells_what_became_of_the_variables()
    {
        Add(_page);
        HtmlClip clip = Clip();
        string oldSize = clip.Variables.Single(v => v.Name.Value == "size").Id.Value.ToString();

        ToolResult<ApplyEditResponse> result = SetSource(clip, _second, quiet: false);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        ApplyEditResponse response = result.Value!;
        string list = $"$/Elements[Id={PlacedElement().Id.Value}]/Objects[Id={clip.Id.Value}]/Variables";
        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.CreatedIds.Select(created => (created.Name, created.Path)), Is.EquivalentTo(clip.Variables
                .Where(v => v.Name.Value is "size" or "headline")
                .Select(v => (v.Name.Value, $"{list}[Id={v.Id.Value}]"))));
            Assert.That(response.Operations, Is.EquivalentTo(new Dictionary<string, int>
            {
                ["set-property"] = 1,
                ["insert-child"] = 2,
                ["remove-child"] = 1,
            }));
            ChangeSetEntry removed = response.Changes!.Single(c => c.Operation == "remove-child");
            Assert.That((removed.Path, removed.TargetId), Is.EqualTo((list, oldSize)));
            Assert.That(removed.OldValue!["Name"]!.GetValue<string>(), Is.EqualTo("size"));
            Assert.That(response.Changes!.Where(c => c.Operation == "insert-child").Select(c => (c.Path, c.Index)),
                Is.All.Matches<(string Path, int? Index)>(change => change.Path == list && change.Index >= 0));
        }
    }

    [Test]
    public void One_undo_takes_back_the_new_source_and_the_variables_that_came_with_it()
    {
        Add(_page);
        HtmlClip clip = Clip();
        (string, Guid)[] before = [.. clip.Variables.Select(v => (v.Name.Value, v.Id.Value))];
        SetSource(clip, _second);
        (string, Guid)[] after = [.. clip.Variables.Select(v => (v.Name.Value, v.Id.Value))];

        Assert.That(_session.History.Undo(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Source.Value!.Uri.LocalPath, Is.EqualTo(_page));
            Assert.That(clip.Variables.Select(v => (v.Name.Value, v.Id.Value)), Is.EquivalentTo(before));
            Assert.That(Describe(clip), Is.EquivalentTo(s_defaults));
        }

        Assert.That(_session.History.Redo(), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(clip.Source.Value!.Uri.LocalPath, Is.EqualTo(_second));
            Assert.That(clip.Variables.Select(v => (v.Name.Value, v.Id.Value)), Is.EquivalentTo(after));
        }
    }

    [Test]
    public void A_variable_that_the_edit_changes_with_the_source_keeps_its_value_whatever_its_type()
    {
        Add(_page);
        HtmlClip clip = Clip();
        Guid size = clip.Variables.Single(v => v.Name.Value == "size").Id.Value;

        ToolResult<ApplyEditResponse> result = SetSource(clip, _second, variables:
        [
            new JsonObject { ["Id"] = size.ToString(), [nameof(HtmlNumberVariable.Value)] = 72 },
            Variable(typeof(HtmlTextVariable), "headline", "Mine"),
        ]);

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(Describe(clip), Does.Contain("size=number 72").And.Contain("headline=text Mine"));
            Assert.That(clip.Variables.Select(v => v.Name.Value), Is.Unique);
        }
    }

    [Test]
    public void A_variable_given_with_a_new_source_takes_the_place_of_the_one_of_its_name()
    {
        Add(_page);
        HtmlClip clip = Clip();
