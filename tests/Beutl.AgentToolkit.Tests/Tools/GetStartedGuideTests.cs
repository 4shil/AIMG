using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Extensions;
using Beutl.AgentToolkit.Installation;
using Beutl.AgentToolkit.Live;
using Beutl.AgentToolkit.Schema;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Shapes;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using ModelContextProtocol.Server;
using DescriptionAttribute = System.ComponentModel.DescriptionAttribute;

namespace Beutl.AgentToolkit.Tests.Tools;

// get_started describes the ways of making visuals (HTML clips, Beutl elements, extensions) without ranking them, and what comes
// first follows the project: the HTML clip workflow for an empty one, the Elements it holds for one that has some.
public sealed class GetStartedGuideTests
{
    // Clients refuse answers of tens of thousands of characters; the answer with a project of hundreds of Elements stays below this.
    private const int MaxAnswerCharacters = 26_000;

    private Beutl.Services.LibraryService _library = null!;

    [SetUp]
    public void SetUpLibrary() => _library = TypeRegistration.CreateLibraryService();

    [TearDown]
    public void DisposeLibrary() => _library.Dispose();

    [Test]
    public void An_empty_project_starts_with_the_options_and_the_html_clip_workflow()
    {
        using var session = new AgentToolkitTestSession(new Scene(1280, 720, "Brand teaser"));

        GettingStartedResponse response = GetStarted(session);

        string[] opening = [GettingStartedGuide.Options, .. GettingStartedGuide.HtmlClips];
        Assert.Multiple(() =>
        {
            Assert.That(response.Project, Is.Not.Null);
            Assert.That(response.Project!.ElementCount, Is.Zero);
            Assert.That(response.Project.Elements, Is.Empty);
            Assert.That(response.Project.Size, Is.EqualTo("1280x720"));
            Assert.That(response.Essentials.Take(opening.Length), Is.EqualTo(opening));
            Assert.That(response.Essentials, Does.Not.Contain(GettingStartedGuide.NoProject));
        });
    }

    [Test]
    public void A_project_with_elements_starts_with_how_to_edit_them_and_lists_them()
    {
        var scene = new Scene(1920, 1080, "Brand teaser");
        Element title = AddElement(scene, "Title", 1, 3, 4, new TextBlock { Text = { Value = "Arkor\nteaser" } });
        Element backdrop = AddElement(scene, "Backdrop", 0, 8, 0,
            new HtmlClip { Source = { Value = HtmlSource.Open("/tmp/intro.html") }, ClipId = { Value = "intro" } });
        scene.Inputs.Add(new SceneInput { Name = { Value = "Accent" } });
        using var session = new AgentToolkitTestSession(scene);

        GettingStartedResponse response = GetStarted(session);

        List<string> essentials = [.. response.Essentials];
        int mechanics = essentials.FindIndex(item => item.Contains("list_instances", StringComparison.Ordinal));
        string[] opening = [GettingStartedGuide.Options, .. GettingStartedGuide.ExistingElements];
        Assert.Multiple(() =>
        {
            Assert.That(response.Project!.ElementCount, Is.EqualTo(2));
            Assert.That(response.Project.OmittedElements, Is.Zero);
            Assert.That(response.Project.SceneInputs, Is.EqualTo(new[] { "Accent" }));
            // By start time, with what each holds and the Id an Id-based patch needs.
            Assert.That(response.Project.Elements[0], Does.StartWith("Backdrop | 0-8 s | row 0 | HtmlClip intro.html#intro | Id " + backdrop.Id.Value));
            Assert.That(response.Project.Elements[1], Is.EqualTo($"Title | 1-4 s | row 4 | TextBlock \"Arkor teaser\" | Id {title.Id.Value}"));
            Assert.That(essentials.Take(opening.Length), Is.EqualTo(opening));
            Assert.That(mechanics, Is.GreaterThan(1));
            Assert.That(essentials.IndexOf(GettingStartedGuide.HtmlClips[0]), Is.GreaterThan(mechanics),
                "the HTML clip workflow is still there, after the mechanics");
        });
    }

    // Nothing is hidden or ranked: whichever comes first, an agent is told everything the other order tells.
    [Test]
    public void The_same_guidance_is_there_whether_the_project_is_empty_or_not()
    {
        using var empty = new AgentToolkitTestSession(new Scene(1280, 720, "Empty"));
        var scene = new Scene(1280, 720, "Filled");
        AddElement(scene, "Title", 0, 2, 0, new TextBlock());
        using var filled = new AgentToolkitTestSession(scene);

        string[] inEmpty = [.. GetStarted(empty).Essentials];
        string[] inFilled = [.. GetStarted(filled).Essentials];

        Assert.That(inFilled, Is.EquivalentTo(inEmpty));
        Assert.That(inFilled, Is.Not.EqualTo(inEmpty));
    }

    [Test]
    public void Without_a_scene_the_answer_has_no_project_and_says_where_it_will_appear()
    {
        var query = new QueryTools(new AgentSessionManager(), new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<GettingStartedResponse> result = query.GetStarted();
        JsonObject json = JsonSerializer.SerializeToNode(result, ToolResultExtensions.ToolSerializerOptions)!["value"]!.AsObject();

        List<string> essentials = [.. result.Value!.Essentials];
        Assert.Multiple(() =>
        {
            Assert.That(result.Value.Project, Is.Null);
            Assert.That(json.ContainsKey("project"), Is.False);
            Assert.That(essentials[0], Is.EqualTo(GettingStartedGuide.Options));
            Assert.That(essentials[1], Is.EqualTo(GettingStartedGuide.HtmlClips[0]));
            Assert.That(essentials, Does.Contain(GettingStartedGuide.NoProject));
        });
    }

    [Test]
    public void A_scene_that_cannot_be_read_does_not_fail_the_answer()
    {
        var manager = new AgentSessionManager();
        manager.UseRequestTarget(() => throw new InvalidOperationException("No such scene."));
        var query = new QueryTools(manager, new SchemaGenerator(_library), TestFonts.Manager);

        ToolResult<GettingStartedResponse> result = query.GetStarted();

        Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
        Assert.That(result.Value!.Project, Is.Null);
    }

    [Test]
    public void A_project_of_hundreds_of_elements_keeps_the_answer_a_size_clients_show()
    {
        var scene = new Scene(1920, 1080, "Big");
        for (int i = 0; i < 500; i++)
        {
            AddElement(scene, $"Element number {i} with a name of some length", i * 0.01, 1, i % 40,
                new TextBlock { Text = { Value = $"A caption of some length, number {i}, for the line" } });
        }

        using var session = new AgentToolkitTestSession(scene);
        ToolResult<GettingStartedResponse> result = CreateQuery(session).GetStarted();
        string json = JsonSerializer.Serialize(result, ToolResultExtensions.ToolSerializerOptions);

        Assert.Multiple(() =>
        {
            Assert.That(result.Value!.Project!.ElementCount, Is.EqualTo(500));
            Assert.That(result.Value.Project.Elements, Has.Count.EqualTo(GettingStartedGuide.MaxElements));
            Assert.That(result.Value.Project.OmittedElements, Is.EqualTo(500 - GettingStartedGuide.MaxElements));
            Assert.That(json.Length, Is.LessThan(MaxAnswerCharacters), $"the answer is {json.Length} characters");
        });
    }

    // A narrated video of 357 s with 436 Elements listed only its first 35 s (#5828). The list now reaches both ends of the
    // timeline, and every Element starts within a stretch of one it lists.
    [Test]
    public void A_long_project_lists_elements_from_the_whole_timeline()
    {
        Scene scene = CreateNarratedScene();
        using var session = new AgentToolkitTestSession(scene);

        ProjectOverview project = GetStarted(session).Project!;

        double[] starts = [.. project.Elements.Select(StartOf)];
        double[] all = [.. scene.Children.Select(element => element.Start.Value.ToSeconds())];
        double stretch = (all.Max() - all.Min()) / (GettingStartedGuide.MaxElements - 1);
        Assert.Multiple(() =>
        {
            Assert.That(project.ElementCount, Is.EqualTo(436));
            Assert.That(project.Elements, Has.Count.EqualTo(GettingStartedGuide.MaxElements));
            Assert.That(project.OmittedElements, Is.EqualTo(436 - GettingStartedGuide.MaxElements));
            Assert.That(starts, Is.Ordered);
            Assert.That(starts[0], Is.EqualTo(all.Min()).Within(stretch));
            Assert.That(starts[^1], Is.EqualTo(all.Max()).Within(stretch));
            Assert.That(all.Max(start => starts.Min(listed => Math.Abs(listed - start))), Is.LessThanOrEqualTo(stretch + 1e-6));
        });
    }

    [Test]
    public void The_same_elements_are_listed_whatever_the_order_of_the_scene()
    {
        using var forward = new AgentToolkitTestSession(CreateNarratedScene(twins: true));
        using var backward = new AgentToolkitTestSession(CreateNarratedScene(reversed: true, twins: true));

        string[] first = [.. GetStarted(forward).Project!.Elements];
        string[] again = [.. GetStarted(forward).Project!.Elements];
        string[] reversed = [.. GetStarted(backward).Project!.Elements];

        Assert.Multiple(() =>
        {
            Assert.That(again, Is.EqualTo(first));
            Assert.That(reversed, Is.EqualTo(first));
        });
    }

    // A title among a run of captions says more about a project than one more caption, and a request names it ("the title at
    // the end"), so it is listed wherever it starts, also between the starts of two captions.
    [TestCase(338.7)]
    [TestCase(120.1)]
    public void A_title_among_a_run_of_captions_is_listed_wherever_it_starts(double start)
    {
        Scene scene = CreateNarratedScene(titleStart: start);
        Element title = scene.Children.Single(element => element.Name.Value == "Ending title");
        using var session = new AgentToolkitTestSession(scene);

        string[] lines = [.. GetStarted(session).Project!.Elements];

        string? line = lines.SingleOrDefault(candidate => candidate.EndsWith($"| Id {title.Id.Value}", StringComparison.Ordinal));
        Assert.Multiple(() =>
        {
            Assert.That(line, Is.Not.Null, "the title is one of the lines");
            Assert.That(line, Does.StartWith("Ending title | ").And.Contain("TextBlock \"The end\""));
        });
    }

    // Where the Elements start does not decide what the list reaches: after 300 of them in the first half minute, one that starts
    // at the 50th minute is still listed.
    [Test]
    public void An_element_that_starts_long_after_a_dense_start_is_listed()
    {
        var scene = new Scene(1280, 720, "Late");
        for (int i = 0; i < 300; i++)
        {
            AddElement(scene, $"Cue {i}", i * 0.1, 0.5, i % 8, new TextBlock());
        }

        Element late = AddElement(scene, "Late cue", 3000, 0.5, 3, new TextBlock());
        using var session = new AgentToolkitTestSession(scene);

        string[] lines = [.. GetStarted(session).Project!.Elements];

        Assert.Multiple(() =>
        {
            Assert.That(lines, Has.Length.EqualTo(GettingStartedGuide.MaxElements));
            Assert.That(lines[^1], Does.EndWith($"| Id {late.Id.Value}"));
            Assert.That(lines.Select(StartOf), Is.Ordered);
        });
    }

    [TestCase(40, 0)]
    [TestCase(41, 1)]
    public void A_project_of_forty_elements_lists_them_all_and_one_more_leaves_one_out(int count, int omitted)
    {
        var scene = new Scene(1280, 720, "Edge");
        for (int i = 0; i < count; i++)
        {
            // Several start together, on several rows.
            AddElement(scene, $"Element {i}", i % 7, 1, i % 5, new TextBlock());
        }

        using var session = new AgentToolkitTestSession(scene);

        ProjectOverview project = GetStarted(session).Project!;

        Assert.Multiple(() =>
        {
            Assert.That(project.ElementCount, Is.EqualTo(count));
            Assert.That(project.Elements, Has.Count.EqualTo(GettingStartedGuide.MaxElements));
            Assert.That(project.Elements, Is.Unique);
            Assert.That(project.OmittedElements, Is.EqualTo(omitted));
            Assert.That(project.Elements.Select(StartOf), Is.Ordered);
        });
    }

    // Two times that Elements start at leave little time to spread over, and the list still fills.
    [Test]
    public void Elements_that_start_together_still_fill_the_list()
    {
        var scene = new Scene(1280, 720, "Cues");
        for (int i = 0; i < 200; i++)
        {
            AddElement(scene, $"Cue {i}", i < 100 ? 0 : 10, 1 + i % 3, i % 30, new TextBlock());
        }
