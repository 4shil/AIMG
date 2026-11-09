using System.Diagnostics;
using System.Reactive.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
using Beutl.Animation;
using Beutl.Collections;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.ColorGradingTab.ViewModels;
using Beutl.Editor.Components.ColorScopesTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.LibraryTab.ViewModels;
using Beutl.Editor.Components.PathEditorTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.WebBrowserTab.ViewModels;
using Beutl.Editor.Observers;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Engine.Expressions;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transitions;
using Beutl.Helpers;
using Beutl.Media;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using FluentAvalonia.UI.Controls;
using Moq;
using Reactive.Bindings;

namespace Beutl.HeadlessUITests;

[TestFixture, NonParallelizable]
public sealed class UsageTelemetryTests
{
    private readonly List<UsageSummary> _summaries = [];
    private UsageTelemetry? _previous;
    private UsageTelemetry _usage = null!;
    private TelemetryConfig _config = null!;
    private ManualTime _time = null!;

    [SetUp]
    public void SetUp()
    {
        _summaries.Clear();
        _previous = UsageTelemetry.Current;
        _config = new TelemetryConfig
        {
            Beutl_Application = { Value = true },
            Beutl_Api_Client = { Value = false },
            Beutl_PackageManagement = { Value = false },
            Beutl_Logging = { Value = false }
        };
        _time = new ManualTime();
        UsageTelemetry.Current = _usage = new(_config, _time, _summaries.Add);
    }

    [TearDown]
    public void TearDown()
    {
        _usage.Dispose();
        UsageTelemetry.Current = _previous;
    }

    [TestCase(null)]
    [TestCase(false)]
    public void Missing_or_disabled_consent_records_nothing(bool? consent)
    {
        _config.Beutl_Application.Value = consent;
        _usage.Record("tool.command", "Timeline", "Paste");
        Assert.That(_usage.Begin("export"), Is.Null);
        _usage.Flush();
        Assert.That(_summaries, Is.Empty);
    }

    [Test]
    public void Incomplete_consent_drops_queued_events()
    {
        _usage.Record("tool.command", "Timeline", "Paste");
        _config.Beutl_Logging.Value = null;
        _usage.Flush();
        Assert.That(_summaries, Is.Empty);
    }

    [Test]
    public void Counts_batch_and_running_time_is_incremental()
    {
        for (int i = 0; i < 5; i++) _usage.Record("tool.command", "VersionControl", "Commit");
        _time.Advance(TimeSpan.FromSeconds(60));
        _usage.Flush();
        _time.Advance(TimeSpan.FromSeconds(30));
        _usage.Dispose();
        Assert.Multiple(() =>
        {
            Assert.That(_summaries.Single(s => s.Key.Event == "tool.command").Count, Is.EqualTo(5));
            Assert.That(_summaries.Count(s => s.Key.Event == "session.started"), Is.EqualTo(1));
            Assert.That(_summaries.Where(s => s.Key.Event == "session.heartbeat").Sum(s => s.DurationMs), Is.EqualTo(90_000));
            Assert.That(_summaries.Count(s => s.Key.Event == "session.ended"), Is.EqualTo(1));
        });
    }

    [Test]
    public void Revoke_and_reenable_drops_pending_and_inflight_data_and_disabled_time()
    {
        using UsageTelemetry.Operation operation = _usage.Begin("export")!;
        _usage.Record("tool.command", "Timeline", "Paste");
        _time.Advance(TimeSpan.FromSeconds(10));
        _config.Beutl_Application.Value = false;
        _time.Advance(TimeSpan.FromHours(1));
        _config.Beutl_Application.Value = true;
        operation.Complete();
        operation.Dispose();
        _time.Advance(TimeSpan.FromSeconds(5));
        _usage.Flush();
        Assert.Multiple(() =>
        {
            Assert.That(_summaries.Any(s => s.Key.Event is "tool.command" or "operation"), Is.False);
            Assert.That(_summaries.Single(s => s.Key.Event == "session.heartbeat").DurationMs, Is.EqualTo(5000));
            Assert.That(_summaries.Count(s => s.Key.Event == "session.started"), Is.EqualTo(1));
        });
    }

    [Test]
    public void Operation_records_failure_by_default_success_and_cancellation_once()
    {
        using (var failed = _usage.Begin("export")) _time.Advance(TimeSpan.FromMilliseconds(25));
        using (var success = _usage.Begin("export"))
        {
            _time.Advance(TimeSpan.FromMilliseconds(50));
            success!.Complete();
            success.Dispose();
        }
        using (var cancelled = _usage.Begin("export")) cancelled!.Complete("cancelled");
        _usage.Flush();
        UsageSummary[] operations = _summaries.Where(s => s.Key.Event == "operation").ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(operations, Has.Length.EqualTo(3));
            Assert.That(operations.All(s => s.Count == 1), Is.True);
            Assert.That(operations.Single(s => s.Key.Outcome == "failed").DurationMs, Is.EqualTo(25));
            Assert.That(operations.Single(s => s.Key.Outcome == "succeeded").DurationMs, Is.EqualTo(50));
        });
    }

    [Test]
    public void Emitter_failure_and_reentrant_revocation_do_not_escape_flush()
    {
        int calls = 0;
        using var usage = new UsageTelemetry(_config, _time, _ =>
        {
            calls++;
            _config.Beutl_Application.Value = false;
            throw new InvalidOperationException("unavailable exporter");
        });
        usage.Record("tool.command", "Timeline", "Paste");
        Assert.DoesNotThrow(usage.Flush);
        Assert.That(calls, Is.EqualTo(1));
    }

    [Test]
    public void Emitted_schema_contains_counts_and_no_user_content()
    {
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == UsageTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activities.Add
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("parent").Start();
        using var usage = new UsageTelemetry(_config, _time);
        usage.Record("tool.command", "VersionControl", "CommitCommand");
        usage.Flush();
        Assert.That(Activity.Current, Is.SameAs(parent));
        Assert.That(activities.Any(a => Equals(a.GetTagItem("beutl.usage.event"), "tool.command")), Is.True,
            string.Join("; ", activities.Select(a => a.DisplayName + ": " + string.Join(",", a.TagObjects))));
        Activity action = activities.Single(a => Equals(a.GetTagItem("beutl.usage.event"), "tool.command"));
        Assert.Multiple(() =>
        {
            Assert.That(action.ParentId, Is.Null);
            Assert.That(action.GetTagItem("beutl.usage.schema_version"), Is.EqualTo(1));
            Assert.That(action.GetTagItem("beutl.usage.count"), Is.EqualTo(1L));
            Assert.That(action.TagObjects.Select(t => t.Key), Is.EquivalentTo(new[]
            { "beutl.usage.schema_version", "beutl.usage.event", "beutl.usage.tool", "beutl.usage.feature",
                "beutl.usage.outcome", "beutl.usage.count", "beutl.usage.duration_ms" }));
        });
    }

    [Test]
    public void Production_redaction_preserves_only_controlled_usage_identifiers()
    {
        // Simulate accounts named Usage and Opacity while also running the real
        // environment redactor. The actual production processor owns exemptions.
        using var processor = new Telemetry.RemoveSensitiveDataProcessor(value =>
            Telemetry.SensitiveData.Sanitize(value)?
                .Replace("Usage", "<User>", StringComparison.OrdinalIgnoreCase)
                .Replace("Opacity", "<Machine>", StringComparison.OrdinalIgnoreCase));
        var activities = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == UsageTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = activity =>
            {
                activity.SetTag("diagnostic.message", "Usage Opacity");
                activity.SetStatus(ActivityStatusCode.Error, "Usage Opacity");
            },
            ActivityStopped = activity =>
            {
                processor.OnEnd(activity);
                activities.Add(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);
        using var usage = new UsageTelemetry(_config, _time);
        usage.Record("editor.property", "Timeline", "RectShape.Opacity");
        usage.Flush();
        Activity summary = activities.Single(a => Equals(a.GetTagItem("beutl.usage.event"), "editor.property"));
        Assert.Multiple(() =>
        {
            Assert.That(summary.DisplayName, Is.EqualTo("Usage.Summary"));
            Assert.That(summary.GetTagItem("beutl.usage.feature"), Is.EqualTo("RectShape.Opacity"));
            Assert.That(summary.GetTagItem("diagnostic.message"), Is.EqualTo("<User> <Machine>"));
            Assert.That(summary.StatusDescription, Is.EqualTo("<User> <Machine>"));
        });

        // Neither a look-alike diagnostic source nor a custom span display name
        // on the real source may bypass diagnostic redaction.
        using var diagnosticSource = new ActivitySource(UsageTelemetry.SourceName);
        using Activity diagnostic = diagnosticSource.StartActivity("Usage.Summary")!;
        diagnostic.SetTag("beutl.usage.schema_version", 1);
        diagnostic.SetTag("beutl.usage.feature", "RectShape.Opacity");
        diagnostic.Stop();
        Assert.That(diagnostic.DisplayName, Is.EqualTo("<User>.Summary"));
        Assert.That(diagnostic.GetTagItem("beutl.usage.feature"), Is.EqualTo("RectShape.<Machine>"));
        using Activity renamed = UsageTelemetry.Source.StartActivity("Usage.Summary")!;
        renamed.SetTag("beutl.usage.schema_version", 1);
        renamed.DisplayName = "Usage Opacity";
        renamed.Stop();
        Assert.That(renamed.DisplayName, Is.EqualTo("<User> <Machine>"));
    }

    [Test]
    public void History_counts_commits_but_not_undo_redo_or_untrusted_names()
    {
        var scene = new Scene(640, 480, "usage-test");
        using var tracked = new TrackedHistory(scene);
        scene.Name.Value = "secret project title";
        tracked.History.Commit("secret command", "secret expression");
        tracked.History.Undo();
        tracked.History.Redo();
        tracked.History.Commit(); // no-op
        _usage.Flush();
        UsageSummary edit = _summaries.Single(s => s.Key.Event == "editor.edit");
        Assert.That(edit.Count, Is.EqualTo(1));
        Assert.That(edit.Key.Feature, Is.EqualTo("PropertyEdit"));
        Assert.That(EditorUsageTracker.GetCommandId("CommandNames.SplitElement"), Is.EqualTo("SplitElement"));
    }

    [TestCase(nameof(Element.Start))]
    [TestCase(nameof(Element.Length))]
    public void Timeline_edits_exclude_propagated_engine_time_ranges(string property)
    {
        var scene = new Scene(640, 480, "usage-test");
        var video = new SourceVideo();
        video.Source.Value = new VideoSource();
        var sound = new Beutl.Audio.SourceSound();
        sound.Source.Value = new SoundSource();
        var element = new Element { Length = { Value = MediaTime.FromSeconds(5) } };
        element.Objects.Add(video);
        element.Objects.Add(sound);
        scene.Children.Add(element);
        var application = new BeutlApplication { Projects = { new Project() } };
        application.Projects[0].Items.Add(scene);
        TimeRange originalRange = element.Range;
        using var tracked = new TrackedHistory(scene);
        tracked.Tracker.ActivateTool(new object(), "Timeline");

        if (property == nameof(Element.Start)) element.Start.Value = MediaTime.FromSeconds(1);
        else element.Length.Value = MediaTime.FromSeconds(10);
        tracked.History.Commit();
        _usage.Flush();

        Assert.That(_summaries.Where(s => s.Key.Event == "editor.property").Select(s => s.Key.Feature),
            Is.EquivalentTo(new[] { "Element." + property }));
        UsageSummary edit = _summaries.Single(s => s.Key.Event == "editor.edit");
        Assert.That(edit.Key.Tool, Is.EqualTo("Timeline"));
        Assert.That(edit.Count, Is.EqualTo(1));
        Assert.That(scene.EnumerateAllChildren<EngineObject>().Select(o => o.TimeRange.Value),
            Is.All.EqualTo(element.Range));

        tracked.History.Undo();
        Assert.That(scene.EnumerateAllChildren<EngineObject>().Select(o => o.TimeRange.Value),
            Is.All.EqualTo(originalRange));
        tracked.History.Redo();
        Assert.That(scene.EnumerateAllChildren<EngineObject>().Select(o => o.TimeRange.Value),
            Is.All.EqualTo(element.Range));
        _usage.Flush();
        Assert.That(_summaries.Single(s => s.Key.Event == "editor.edit").Count, Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Animation_and_expression_assignments_and_removal_report_the_owning_property(bool expression)
    {
        (Scene scene, var shape, _) = CreateShapeScene();
        using var tracked = new TrackedHistory(scene);
        shape.Opacity.Value = 90;
        tracked.History.Commit();
        _usage.Flush();
        Assert.That(_summaries.Single(s => s.Key.Event == "editor.property").Key.Feature, Is.EqualTo("RectShape.Opacity"));
        _summaries.Clear();

        if (expression) shape.Opacity.Expression = new StringExpression<float>("42 + 8");
        else shape.Opacity.SetKeyFrameAnimation(new KeyFrameAnimation<float>());
        tracked.History.Commit();
        _usage.Flush();
        UsageSummary assignment = _summaries.Single(s => s.Key.Event == "editor.property");
        Assert.That(assignment.Key.Feature, Is.EqualTo("RectShape.Opacity"));
        Assert.That(assignment.Count, Is.EqualTo(1));
        _summaries.Clear();

        if (expression) shape.Opacity.Expression = null;
        else shape.Opacity.SetKeyFrameAnimation(null);
        tracked.History.Commit();
        _usage.Flush();
        UsageSummary removal = _summaries.Single(s => s.Key.Event == "editor.property");
        Assert.That(removal.Key.Feature, Is.EqualTo("RectShape.Opacity"));
        Assert.That(removal.Count, Is.EqualTo(1));
    }

    [Test]
    public void Shadowed_properties_like_ClipTransition_Duration_are_recorded_without_throwing()
    {
        var scene = new Scene(640, 480, "usage-test");
        var transition = new FadeTransition();
        var element = new Element
        {
            Length = { Value = MediaTime.FromSeconds(5) },
            EnterTransition = { Value = transition }
        };
        scene.Children.Add(element);
        using var tracked = new TrackedHistory(scene);

        transition.Duration.Value = MediaTime.FromSeconds(1);
        tracked.History.Commit();
        _usage.Flush();

        UsageSummary property = _summaries.Single(s => s.Key.Event == "editor.property");
        Assert.That(property.Key.Feature, Is.EqualTo("FadeTransition.Duration"));
        Assert.That(property.Count, Is.EqualTo(1));
    }

    [Test]
    public void Direct_animation_and_expression_changes_count_one_property_per_transaction()
    {
        (Scene scene, var shape, _) = CreateShapeScene();
        using var tracked = new TrackedHistory(scene);
        shape.Opacity.Value = 90;
        shape.Opacity.SetKeyFrameAnimation(new KeyFrameAnimation<float>());
        shape.Opacity.Expression = new StringExpression<float>("42");
        tracked.History.Commit();
        _usage.Flush();
        UsageSummary property = _summaries.Single(s => s.Key.Event == "editor.property");
        Assert.That(property.Key.Feature, Is.EqualTo("RectShape.Opacity"));
        Assert.That(property.Count, Is.EqualTo(1));
        Assert.That(_summaries.Single(s => s.Key.Event == "editor.edit").Count, Is.EqualTo(1));
    }

    [Test]
    public void Effects_are_counted_once_per_type_and_disabled_effects_are_excluded()
    {
        var group = new FilterEffectGroup();
        group.Children.Add(new Blur());
        group.Children.Add(new Blur());
        group.Children.Add(new DropShadow { IsEnabled = { Value = false } });
        (Scene scene, _, _) = CreateShapeScene(group);
        using var tracked = new TrackedHistory(scene);
        scene.Name.Value = "changed";
        tracked.History.Commit();
        _usage.Flush();
        Assert.That(_summaries.Where(s => s.Key.Event == "effect.used").Select(s => (s.Key.Feature, s.Count)),
            Is.EquivalentTo(new[] { ("Blur", 1L) }));
    }

    [Test]
    public void Unrelated_boolean_commits_do_not_traverse_the_effect_inventory()
    {
        var scene = new CountingScene();
        (_, var shape, var element) = CreateShapeScene(new Blur(), scene);
        using var tracked = new TrackedHistory(scene);
        Assert.That(scene.HierarchyReads, Is.GreaterThan(0), "The initial inventory must still be scanned.");
        scene.HierarchyReads = 0;
        for (int i = 0; i < 4; i++)
        {
            element.IsLocked.Value = !element.IsLocked.Value;
            shape.IsTimeAnchor.Value = !shape.IsTimeAnchor.Value;
            tracked.History.Commit();
        }
        _usage.Flush();
        Assert.Multiple(() =>
        {
            Assert.That(scene.HierarchyReads, Is.Zero, "Unrelated booleans must not trigger a scene-wide scan.");
            Assert.That(_summaries.Single(s => s.Key.Event == "editor.edit").Count, Is.EqualTo(4));
            Assert.That(_summaries.Single(s => s.Key.Event == "effect.used").Count, Is.EqualTo(1));
        });
    }

    [TestCase("effect")]
    [TestCase("group")]
    [TestCase("object")]
    [TestCase("element")]
    public void Enabling_effects_and_their_ancestors_rescans_nested_property_paths(string target)
    {
        var scene = new CountingScene();
        var blur = new Blur();
        var group = new FilterEffectGroup();
        group.Children.Add(blur);
        (_, var shape, var element) = CreateShapeScene(group, scene);
        Action<bool> setEnabled = target switch
        {
            "effect" => enabled => blur.IsEnabled.Value = enabled,
            "group" => enabled => group.IsEnabled.Value = enabled,
            "object" => enabled => shape.IsEnabled.Value = enabled,
            _ => enabled => element.IsEnabled.Value = enabled
        };
        setEnabled(false);
        using var tracked = new TrackedHistory(scene);
        _usage.Flush();
        Assert.That(_summaries.Any(s => s.Key.Event == "effect.used"), Is.False);
        scene.HierarchyReads = 0;

        setEnabled(true);
        tracked.History.Commit();
        Assert.That(scene.HierarchyReads, Is.EqualTo(1));
        _usage.Flush();
        scene.HierarchyReads = 0;
        setEnabled(false);
        tracked.History.Commit();
        Assert.That(scene.HierarchyReads, Is.Zero, "Disabling cannot introduce an unobserved enabled effect.");
        setEnabled(true);
        tracked.History.Commit();
        _usage.Flush();
        Assert.That(_summaries.Single(s => s.Key.Event == "effect.used").Key.Feature, Is.EqualTo("Blur"));
        Assert.That(_summaries.Single(s => s.Key.Event == "effect.used").Count, Is.EqualTo(1));
    }

    [AvaloniaTest]
    [TestCase(false)]
    [TestCase(true)]
    public void Revocation_retries_only_effects_not_yet_emitted(bool fromBackground)
    {
        var group = new FilterEffectGroup();
        group.Children.Add(new Blur());
        (Scene scene, _, _) = CreateShapeScene(group);
        using var tracked = new TrackedHistory(scene);
        _usage.Flush(); // Blur is already emitted and must never be counted twice.
        group.Children.Add(new DropShadow());
        tracked.History.Commit(); // DropShadow is still pending when collection is revoked.
        _config.Beutl_Application.Value = false;
        if (fromBackground) Task.Run(() => _config.Beutl_Application.Value = true).GetAwaiter().GetResult();
        else _config.Beutl_Application.Value = true;
        HeadlessTestHelpers.Settle();
        _usage.Flush();
        _config.Beutl_Application.Value = false;
        _config.Beutl_Application.Value = true;
        _usage.Flush();
        Assert.That(_summaries.Where(s => s.Key.Event == "effect.used").Select(s => (s.Key.Feature, s.Count)),
            Is.EquivalentTo(new[] { ("Blur", 1L), ("DropShadow", 1L) }));
    }

    [AvaloniaTest]
    public void Batched_effect_observations_remain_once_per_editor_after_reentrant_opt_in()
