using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Media.Imaging;
using Beutl.AgentHost;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Sessions;
using Beutl.Configuration;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Shapes;
using Beutl.Media;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Services.PrimitiveImpls;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Moq;
using Reactive.Bindings;
using SkiaSharp;
using static Beutl.HeadlessUITests.AgentHostTestHelpers;

namespace Beutl.HeadlessUITests;

[TestFixture]
public sealed class AgentHostSceneRoutingTests
{
    [AvaloniaTest]
    public async Task Read_editor_context_tracks_live_selection_playhead_and_timeline_without_changing_them()
    {
        var (_, scene, editor) = await TestShell.OpenNewSceneAsync("live-context", 720, 480, 24,
            duration: MediaTime.FromSeconds(6));
        var element = new Element { Length = { Value = MediaTime.FromSeconds(2) } };
        element.Uri = new Uri(scene.Uri!, $"{element.Id.Value:N}.belm");
        var shape = new RectShape();
        element.Objects.Add(shape);
        scene.Children.Add(element);
        var clock = editor.GetRequiredService<IEditorClock>();
        var selection = editor.GetRequiredService<IEditorSelection>();
        selection.Select(element);
        clock.Seek(MediaTime.FromSeconds(1.5));

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var tool = (await client.ListToolsAsync()).Single(tool => tool.Name == "read_editor_context");
        Assert.That(tool.ProtocolTool.Annotations?.ReadOnlyHint, Is.True);
        Assert.That(tool.JsonSchema.GetProperty("properties").TryGetProperty("sceneId", out _), Is.False);

        var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.IsSelected.Value = true;
        var timelineView = new TimelineTabView { DataContext = timeline };
        var window = new Window { Content = timelineView, Width = 400, Height = 300 };
        window.Show();
        try
        {
            timeline.Options.Value = timeline.Options.Value with
            {
                Scale = 2,
                Offset = new System.Numerics.Vector2((float)(2 * FrameNumberHelper.SecondWidth), 0)
            };
            HeadlessTestHelpers.Render();
            ScrollViewer scroll = timelineView.FindControl<ScrollViewer>("ContentScroll")!;
            await HeadlessTestHelpers.WaitUntilAsync(() => scroll.Viewport.Width > 0);
            JsonObject context = Success(await client.CallToolAsync("read_editor_context"));
            Assert.Multiple(() =>
            {
                Assert.That(context["sceneId"]!.GetValue<Guid>(), Is.EqualTo(scene.Id.Value));
                Assert.That(context["selectedElementIds"]!.AsArray().Select(value => value!.GetValue<Guid>()),
                    Is.EqualTo(new[] { element.Id.Value }));
                Assert.That(context["selectedObjectId"], Is.Null);
                Assert.That(context["playheadSeconds"]!.GetValue<double>(), Is.EqualTo(1.5));
                Assert.That(context["playheadFrame"]!.GetValue<long>(), Is.EqualTo(36));
                Assert.That(context["timeline"]!["startSeconds"]!.GetValue<double>(), Is.EqualTo(scroll.Offset.X.PixelToTime(2).ToSeconds()));
                Assert.That(context["timeline"]!["endSeconds"]!.GetValue<double>(), Is.EqualTo((scroll.Offset.X + scroll.Viewport.Width).PixelToTime(2).ToSeconds()));
                Assert.That(context["timeline"]!["zoom"]!.GetValue<float>(), Is.EqualTo(2));
                Assert.That(selection.SelectedObject.Value, Is.SameAs(element));
                Assert.That(SelectedScene(), Is.SameAs(scene));
            });

            selection.Select(shape);
            clock.Seek(MediaTime.FromSeconds(2));
            timelineView.IsVisible = false;
            Assert.That(timeline.IsSelected.Value, Is.True, "A selected tab can still have a hidden view.");
            JsonObject updated = Success(await client.CallToolAsync("read_editor_context"));
            Assert.Multiple(() =>
            {
                Assert.That(updated["selectedObjectId"]!.GetValue<Guid>(), Is.EqualTo(shape.Id.Value));
                Assert.That(updated["playheadFrame"]!.GetValue<long>(), Is.EqualTo(48));
                Assert.That(updated["timeline"], Is.Null);
            });
        }
        finally
        {
            window.Close();
            timelineView.DataContext = null;
        }

        await TestShell.Editor.CloseTabItem(TestShell.Editor.SelectedTabItem.Value!, saveChanges: false);
        AssertError(await client.CallToolAsync("read_editor_context"), ErrorCode.NoActiveEditorSession);
    }

    [AvaloniaTest]
    public async Task Read_editor_context_does_not_report_a_cached_viewport_without_a_visible_timeline()
    {
        var (_, _, editor) = await TestShell.OpenNewSceneAsync("hidden-live-context");
        var timeline = editor.FindToolTab<TimelineTabViewModel>()!;
        timeline.IsSelected.Value = true;
        timeline.ViewportWidth.Value = 400;
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        JsonObject context = Success(await client.CallToolAsync("read_editor_context"));
        Assert.That(context["timeline"], Is.Null);
    }

    // get_started lists the Elements of the scene it is given, without changing the visible editor, and answers as before without one.
    [AvaloniaTest]
    public async Task Get_started_lists_the_elements_of_the_scene_it_is_given()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var seed = Target(second.Id.Value);
        seed["schemaVersion"] = "1";
        seed["patch"] = new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["$type"] = "[Beutl.ProjectSystem]:Element",
                ["Name"] = "Title",
                ["Start"] = "00:00:01",
                ["Length"] = "00:00:03"
            })
        };
        Success(await client.CallToolAsync("apply_edit", seed));
        Element title = second.Children.Single();

        var getStarted = (await client.ListToolsAsync()).Single(tool => tool.Name == "get_started").JsonSchema;
        JsonObject given = Success(await client.CallToolAsync("get_started", Target(second.Id.Value)));
        JsonObject without = Success(await client.CallToolAsync("get_started"));

        Assert.Multiple(() =>
        {
            Assert.That(getStarted.GetProperty("properties").TryGetProperty("sceneId", out _), Is.True);
            Assert.That(getStarted.TryGetProperty("required", out JsonElement required)
                        && required.EnumerateArray().Any(item => item.GetString() == "sceneId"), Is.False);
            Assert.That(given["project"]!["scene"]!.GetValue<string>(), Is.EqualTo("Second"));
            Assert.That(given["project"]!["elementCount"]!.GetValue<int>(), Is.EqualTo(1));
            Assert.That(given["project"]!["elements"]![0]!.GetValue<string>(),
                Does.StartWith("Title | 1-4 s |").And.EndWith($"| Id {title.Id.Value}"));
            Assert.That(without.ContainsKey("project"), Is.False);
            Assert.That(SelectedScene(), Is.SameAs(first), "Asking for a scene's Elements must not activate its tab.");
        });
    }

    [AvaloniaTest]
    public async Task Scene_calls_require_a_target_and_preserve_the_visible_editor()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        if (TestShell.Editor.TryGetTabItem(second, out var secondTab))
            await TestShell.Editor.CloseTabItem(secondTab, saveChanges: false);
        var visibleTab = TestShell.Editor.SelectedTabItem.Value;
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var tools = await client.ListToolsAsync();
        Assert.Multiple(() =>
        {
            Assert.That(tools.Select(tool => tool.Name), Does.Not.Contain("attach_active_editor"));
            string[] sceneTools =
            [
                "apply_edit", "read_document", "search_elements", "undo", "render_still", "add_scene", "save_project",
                "split_elements", "slip_elements", "ripple_delete", "ripple_trim", "close_gap",
                "duplicate_elements", "roll_elements", "slide_elements",
                "split_on_silence", "split_on_cuts", "find_gaps", "close_all_gaps", "save_object_template", "apply_object_template",
                "import_subtitles", "list_subtitles", "export_subtitles",
                "list_markers", "add_marker", "edit_marker", "remove_marker", "compare_scene_with_media"
            ];
            foreach (string name in sceneTools)
            {
                JsonElement schema = tools.Single(tool => tool.Name == name).JsonSchema;
                Assert.That(schema.GetProperty("required").EnumerateArray().Select(item => item.GetString()),
                    Does.Contain("sceneId").And.Not.Contain("session"), name);
                Assert.That(schema.GetProperty("properties").TryGetProperty("session", out _), Is.False, name);
            }
            JsonElement detectSchema = tools.Single(tool => tool.Name == "detect_cuts").JsonSchema;
            Assert.Multiple(() =>
            {
                Assert.That(detectSchema.GetProperty("properties").TryGetProperty("sceneId", out _), Is.True);
                string?[] requiredFields = detectSchema.TryGetProperty("required", out JsonElement detectRequired)
                    ? detectRequired.EnumerateArray().Select(item => item.GetString()).ToArray()
                    : [];
                Assert.That(requiredFields, Does.Not.Contain("sceneId"));
            });
        });

        JsonObject listing = Success(await client.CallToolAsync("list_scenes"));
        Assert.Multiple(() =>
        {
            Assert.That(listing["scenes"]!.AsArray().Select(scene => scene!["sceneId"]!.GetValue<string>()),
                Is.EquivalentTo(new[] { first.Id.Value.ToString(), second.Id.Value.ToString() }));
            Assert.That(listing["activeSceneId"]!.GetValue<string>(), Is.EqualTo(first.Id.Value.ToString()));
            Assert.That(TestShell.Editor.TryGetTabItem(second, out _), Is.False);
        });

        var missingTarget = new Dictionary<string, object?>
        {
            ["schemaVersion"] = "1",
            ["patch"] = new JsonObject { ["Name"] = "wrong" }
        };
        AssertError(await client.CallToolAsync("apply_edit", missingTarget), ErrorCode.ValidationRejected);
        AssertError(await client.CallToolAsync("read_document", Target(Guid.NewGuid())), ErrorCode.StaleHandle);
        var unknown = Target(second.Id.Value);
        unknown["unexpected"] = true;
        AssertError(await client.CallToolAsync("read_document", unknown), ErrorCode.ValidationRejected);
        var legacy = Target(second.Id.Value);
        legacy["session"] = first.Id.Value.ToString();
        AssertError(await client.CallToolAsync("save_project", legacy), ErrorCode.ValidationRejected);
        Assert.That(SelectedScene(), Is.SameAs(first), "Rejected calls must not activate another tab.");

        Success(await client.CallToolAsync("read_document", Target(second.Id.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(SelectedScene(), Is.SameAs(first));
            Assert.That(TestShell.Editor.SelectedTabItem.Value, Is.SameAs(visibleTab));
            Assert.That(TestShell.Editor.TryGetTabItem(second, out var backgroundTab), Is.True);
            Assert.That(backgroundTab!.IsSelected.Value, Is.False);
        });
        Success(await client.CallToolAsync("read_document_summary", Target(first.Id.Value)));
        var seed = Target(second.Id.Value);
        seed["schemaVersion"] = "1";
        seed["patch"] = new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["$type"] = "[Beutl.ProjectSystem]:Element",
                ["Start"] = "00:00:00",
                ["Length"] = "00:00:04"
            })
        };
        Success(await client.CallToolAsync("apply_edit", seed));
        Element clip = second.Children.Single();

        AssertError(await client.CallToolAsync("search_elements"), ErrorCode.ValidationRejected);
        JsonArray matches = Success(await client.CallToolAsync("search_elements", Target(second.Id.Value)))["matches"]!.AsArray();
        Assert.That(matches.Single()!["elementId"]!.GetValue<string>(), Is.EqualTo(clip.Id.Value.ToString()));
        Assert.That(SelectedScene(), Is.SameAs(first), "Searching the background scene must not activate its tab.");

        var split = Target(second.Id.Value);
        split["elementIds"] = new[] { clip.Id.Value.ToString() };
        split["timeSeconds"] = 2;
        Assert.That(Success(await client.CallToolAsync("split_elements", split))["changed"]!.GetValue<bool>(), Is.True);
        Assert.That(second.Children, Has.Count.EqualTo(2));
        Assert.That(clip.Length.Value, Is.EqualTo(MediaTime.FromSeconds(2)));
        JsonObject undo = Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.That(undo["applied"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(second.Children.Single(), Is.SameAs(clip));
        Assert.That(clip.Length.Value, Is.EqualTo(MediaTime.FromSeconds(4)));

        seed["patch"] = new JsonObject
        {
            ["Elements"] = new JsonArray(new JsonObject
            {
                ["$type"] = "[Beutl.ProjectSystem]:Element",
                ["Start"] = "00:00:04.5",
                ["Length"] = "00:00:00.5"
            })
        };
        Success(await client.CallToolAsync("apply_edit", seed));
        Element follower = second.Children.Single(element => element != clip);
        var gapArgs = Target(second.Id.Value);
        JsonObject gap = Success(await client.CallToolAsync("find_gaps", gapArgs))["gaps"]!.AsArray().Single()!.AsObject();
        Assert.That(gap["startSeconds"]!.GetValue<double>(), Is.EqualTo(4));
        Assert.That(gap["endSeconds"]!.GetValue<double>(), Is.EqualTo(4.5));
        Assert.That(Success(await client.CallToolAsync("close_all_gaps", gapArgs))["closedGapCount"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4)));
        undo = Success(await client.CallToolAsync("undo", gapArgs));
        Assert.That(undo["applied"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(follower.Start.Value, Is.EqualTo(MediaTime.FromSeconds(4.5)));

        clip.AddObject(new SceneSound { ReferencedScene = { Value = first } });
        var silence = Target(second.Id.Value);
        silence["elementIds"] = new[] { clip.Id.Value.ToString() };
        silence["mode"] = "delete_silence";
        Assert.That(Success(await client.CallToolAsync("split_on_silence", silence))["changed"]!.GetValue<bool>(), Is.True);
        Assert.That(second.Children.Single(), Is.SameAs(follower));
        undo = Success(await client.CallToolAsync("undo", gapArgs));
        Assert.That(undo["applied"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(second.Children, Does.Contain(clip));
        Assert.That(SelectedScene(), Is.SameAs(first));
        JsonObject status = Success(await client.CallToolAsync("read_operation_status"));
        Assert.That(status["hasActiveSession"]!.GetValue<bool>(), Is.False,
            "A new request must not inherit a previous call's scene binding.");
    }

    [AvaloniaTest]
    public async Task Subtitle_tools_use_the_background_scene_and_its_undo_history()
    {
        (Scene first, Scene second, string directory) = await CreateScenesAsync();
        string path = Path.Combine(directory, "captions.srt");
        await File.WriteAllTextAsync(path, """
            1
            00:00:01,234 --> 00:00:01,800
            On the second scene

            2
            00:00:01,500 --> 00:00:02,456
            Overlapping caption
            """);
        second.Layers.Add(new TimelineLayer { ZIndex = { Value = 0 }, IsLocked = { Value = true } });

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);
        var import = Target(second.Id.Value);
        import["path"] = path;
        AssertError(await client.CallToolAsync("import_subtitles", new Dictionary<string, object?> { ["path"] = path }),
            ErrorCode.ValidationRejected);
        string[] ids = Success(await client.CallToolAsync("import_subtitles", import))["createdElementIds"]!
            .AsArray().Select(item => item!.GetValue<string>()).ToArray();
        JsonArray cues = Success(await client.CallToolAsync("list_subtitles", Target(second.Id.Value)))["cues"]!.AsArray();
        JsonArray firstCues = Success(await client.CallToolAsync("list_subtitles", Target(first.Id.Value)))["cues"]!.AsArray();
        Assert.Multiple(() =>
        {
            Assert.That(cues.Select(cue => cue!["elementId"]!.GetValue<string>()), Is.EqualTo(ids));
            Assert.That(cues.Select(cue => cue!["layer"]!.GetValue<int>()), Is.EqualTo(new[] { 1, 2 }));
            Assert.That(cues[0]!["text"]!.GetValue<string>(), Is.EqualTo("On the second scene"));
            Assert.That(cues[0]!["startSeconds"]!.GetValue<double>(), Is.EqualTo(1.234).Within(0.000001));
            Assert.That(firstCues, Is.Empty);
            Assert.That(SelectedScene(), Is.SameAs(first));
        });

        string outputPath = Path.Combine(directory, "captions.vtt");
        var export = Target(first.Id.Value);
        export["outputPath"] = outputPath;
        export["elementIds"] = ids;
        AssertError(await client.CallToolAsync("export_subtitles", export), ErrorCode.StaleHandle);
        Assert.That(File.Exists(outputPath), Is.False);
        export["sceneId"] = second.Id.Value.ToString();
        Assert.That(Success(await client.CallToolAsync("export_subtitles", export))["cueCount"]!.GetValue<int>(), Is.EqualTo(2));
        Assert.That(await File.ReadAllTextAsync(outputPath), Does.Contain("00:00:01.234 --> 00:00:01.800"));

        JsonObject undone = Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(undone["applied"]!.AsArray(), Has.Count.EqualTo(1));
            Assert.That(second.Children, Is.Empty);
            Assert.That(second.IsLayerLocked(0), Is.True);
            Assert.That(first.Children, Is.Empty);
            Assert.That(SelectedScene(), Is.SameAs(first));
        });
    }

    [AvaloniaTest]
    public async Task Marker_tools_route_to_the_target_scene_without_changing_selection()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        AddRectangle(second, new SolidColorBrush(Colors.Blue));
        Element element = second.Children.Single();
        RectShape shape = element.Objects.OfType<RectShape>().Single();

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var add = Target(second.Id.Value);
        add["elementTimeSeconds"] = 0.5;
        add["elementId"] = element.Id.Value.ToString();
        add["objectId"] = shape.Id.Value.ToString();
        add["propertyName"] = nameof(RectShape.Width);
        add["name"] = "Check width";
        add["note"] = "Needs tweak";
        string markerId = Success(await client.CallToolAsync("add_marker", add))["marker"]!["id"]!.GetValue<string>();

        JsonArray secondMarkers = Success(await client.CallToolAsync("list_markers", Target(second.Id.Value)))["markers"]!.AsArray();
        JsonArray firstMarkers = Success(await client.CallToolAsync("list_markers", Target(first.Id.Value)))["markers"]!.AsArray();

        var edit = Target(second.Id.Value);
        edit["markerId"] = markerId;
        edit["note"] = "Done";
        Success(await client.CallToolAsync("edit_marker", edit));

        var remove = Target(second.Id.Value);
        remove["markerId"] = markerId;
        Success(await client.CallToolAsync("remove_marker", remove));

        Assert.Multiple(() =>
        {
            Assert.That(secondMarkers, Has.Count.EqualTo(1));
            Assert.That(secondMarkers[0]!["scope"]!.GetValue<string>(), Is.EqualTo("property"));
            Assert.That(secondMarkers[0]!["targetResolved"]!.GetValue<bool>(), Is.True);
            Assert.That(firstMarkers, Is.Empty);
            Assert.That(element.Markers, Is.Empty);
            Assert.That(SelectedScene(), Is.SameAs(first));
        });

        Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.Multiple(() =>
        {
            Assert.That(element.Markers, Has.Count.EqualTo(1));
            Assert.That(element.Markers[0].Note.Value, Is.EqualTo("Done"));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });
    }

    [AvaloniaTest]
    public async Task Object_templates_can_be_saved_and_applied_in_a_background_scene()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        var sourceBrush = new SolidColorBrush(Colors.Lime);
        var originalBrush = new SolidColorBrush(Colors.Red);
        AddRectangle(first, new SolidColorBrush(Colors.Blue));
        AddRectangle(second, sourceBrush);
        RectShape source = second.Children.Single().Objects.OfType<RectShape>().Single();
        var target = new RectShape { Fill = { Value = originalBrush } };
        second.Children.Single().AddObject(target);

        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        var save = Target(first.Id.Value);
        save["objectId"] = sourceBrush.Id.Value.ToString();
        save["name"] = "Background brush";
        AssertError(await client.CallToolAsync("save_object_template", save), ErrorCode.StaleHandle);

        save["sceneId"] = second.Id.Value.ToString();
        string templateId = Success(await client.CallToolAsync("save_object_template", save))["templateId"]!.GetValue<string>();
        JsonObject listed = Success(await client.CallToolAsync("list_templates",
            new Dictionary<string, object?> { ["baseType"] = "Brush" }));
        Assert.That(listed["templates"]!.AsArray().Any(item => item!["templateId"]!.GetValue<string>() == templateId), Is.True);

        var apply = Target(second.Id.Value);
        apply["templateId"] = templateId;
        apply["objectId"] = target.Id.Value.ToString();
        apply["propertyName"] = nameof(target.Fill);
        JsonObject applied = Success(await client.CallToolAsync("apply_object_template", apply));
        Assert.Multiple(() =>
        {
            Assert.That(applied["objectId"]!.GetValue<string>(), Is.EqualTo(target.Fill.Value!.Id.Value.ToString()));
            Assert.That(((SolidColorBrush)target.Fill.Value!).Color.Value, Is.EqualTo(Colors.Lime));
            Assert.That(source.Fill.Value, Is.SameAs(sourceBrush));
            Assert.That(SelectedScene(), Is.SameAs(first));
        });

        JsonObject undone = Success(await client.CallToolAsync("undo", Target(second.Id.Value)));
        Assert.That(undone["applied"]!.AsArray(), Has.Count.EqualTo(1));
        Assert.That(target.Fill.Value, Is.SameAs(originalBrush));
        Assert.That(SelectedScene(), Is.SameAs(first));
    }

    [AvaloniaTest]
    public async Task Grouped_timeline_edits_use_the_background_scenes_undo_history()
    {
        (Scene first, Scene second, _) = await CreateScenesAsync();
        if (TestShell.Editor.TryGetTabItem(second, out var secondTab))
            await TestShell.Editor.CloseTabItem(secondTab, saveChanges: false);

        Element[] clips =
        [
            AddClip(0, 1, 0), AddClip(1, 2, 0), AddClip(3, 2, 0),
            AddClip(0, 1, 1), AddClip(1, 2, 1), AddClip(3, 2, 1)
        ];
        var group = ImmutableHashSet.Create(clips[1].Id.Value, clips[4].Id.Value);
        second.Groups.Add(group);
        string anchor = clips[1].Id.Value.ToString();
        TimeRange[] before = clips.Select(element => element.Range).ToArray();
        await using var host = CreateHost();
        await host.StartAsync();
        await using McpClient client = await ConnectAsync(host);

        (string Tool, (string Key, object Value)[] Arguments, int AffectedCount)[] edits =
