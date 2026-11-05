using System.Globalization;
using System.Text.Json.Nodes;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tests.Helpers;
using Beutl.AgentToolkit.Tools;
using Beutl.Engine;
using Beutl.Extensibility;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.ProjectSystem;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Beutl.AgentToolkit.Tests.Rendering;

public sealed class RenderToolsStoryboardTests
{
    [Test]
    public void Live_scene_snapshot_is_created_on_session_dispatcher()
    {
        var scene = new Scene(320, 180, "live")
        {
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.scene")),
            Duration = { Value = MediaTime.FromSeconds(2) }
        };
        using var session = new DispatchingTestSession(scene, rootOnlyInsideDispatch: true);

        Assert.Throws<InvalidOperationException>(() => _ = session.Root);
        Scene snapshot = RenderTools.CreateSceneSnapshot(session);

        Assert.Multiple(() =>
        {
            Assert.That(session.InvokeCount, Is.EqualTo(1));
            Assert.That(snapshot, Is.Not.SameAs(scene));
            Assert.That(snapshot.FrameSize.Value, Is.EqualTo(scene.FrameSize.Value));
            Assert.That(snapshot.Duration.Value, Is.EqualTo(scene.Duration.Value));
            Assert.That(snapshot.Uri, Is.EqualTo(scene.Uri));
        });
    }

    [Test]
    public void Derived_storyboard_shots_normalize_element_midpoints_to_scene_relative_times()
    {
        var scene = new Scene(16, 9, "trimmed")
        {
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.scene")),
            Start = { Value = MediaTime.FromSeconds(5) },
            Duration = { Value = MediaTime.FromSeconds(10) }
        };
        scene.Children.Add(new Element
        {
            Name = { Value = "before-trim" },
            Start = { Value = MediaTime.Zero },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.belm"))
        });
        scene.Children.Add(new Element
        {
            Name = { Value = "clip" },
            Start = { Value = MediaTime.FromSeconds(5) },
            Length = { Value = MediaTime.FromSeconds(10) },
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.belm"))
        });

        RenderTools.ResolvedStoryboardFrame[] frames =
            RenderTools.ResolveStoryboardFrames(scene, shots: null, timeSeconds: null, subdivisionLevel: 0).ToArray();

        Assert.Multiple(() =>
        {
            // "before-trim" sits wholly before the visible window, so it derives no shot; "clip"
            // midpoint (absolute 10s) becomes scene-relative 5s, not the double-offset 10s.
            Assert.That(frames.Select(frame => frame.Name), Is.EqualTo(new[] { "clip" }));
            Assert.That(frames.Select(frame => frame.Time),
                Is.EqualTo(new[] { MediaTime.FromSeconds(5) }));
        });
    }

    [Test]
    public void Derived_storyboard_shots_skip_disabled_and_off_window_elements()
    {
        var scene = new Scene(16, 9, "filtered")
        {
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.scene")),
            Duration = { Value = MediaTime.FromSeconds(10) }
        };
        scene.Children.Add(new Element
        {
            Name = { Value = "visible" },
            Start = { Value = MediaTime.FromSeconds(2) },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.belm"))
        });
        scene.Children.Add(new Element
        {
            Name = { Value = "disabled" },
            IsEnabled = { Value = false },
            Start = { Value = MediaTime.FromSeconds(4) },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.belm"))
        });
        scene.Children.Add(new Element
        {
            Name = { Value = "after-window" },
            Start = { Value = MediaTime.FromSeconds(12) },
            Length = { Value = MediaTime.FromSeconds(2) },
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.belm"))
        });
        scene.Children.Add(new Element
        {
            Name = { Value = "zero-length" },
            Start = { Value = MediaTime.FromSeconds(5) },
            Length = { Value = MediaTime.Zero },
            Uri = new Uri(Path.Combine(TestContext.CurrentContext.WorkDirectory, $"{Guid.NewGuid():N}.belm"))
        });

        RenderTools.ResolvedStoryboardFrame[] frames =
            RenderTools.ResolveStoryboardFrames(scene, shots: null, timeSeconds: null, subdivisionLevel: 0).ToArray();

        // Only the enabled, in-window, non-empty element contributes a derived shot; the others would
        // add blank frames and burn the subdivision cap.
        Assert.That(frames.Select(frame => frame.Name), Is.EqualTo(new[] { "visible" }));
    }

    [Test]
    public void Explicit_storyboard_shots_at_the_scene_end_clamp_to_the_last_renderable_flick()
    {
        var scene = new Scene(16, 9, "shot-end") { Duration = { Value = MediaTime.FromSeconds(4) } };

        RenderTools.ResolvedStoryboardFrame[] fromShots =
            RenderTools.ResolveStoryboardFrames(scene, [new("end", 4.0)], timeSeconds: null, subdivisionLevel: 0).ToArray();
        RenderTools.ResolvedStoryboardFrame[] fromTimes =
            RenderTools.ResolveStoryboardFrames(scene, shots: null, timeSeconds: [4.0], subdivisionLevel: 0).ToArray();

        Assert.Multiple(() =>
        {
            // A shot at exactly Duration renders past every element (Range end is exclusive); both the
            // explicit shots and explicit timeSeconds branches must pull it one tick inside.
            Assert.That(fromShots[^1].Time, Is.EqualTo(scene.Duration.Value - new MediaTime(1)));
            Assert.That(fromTimes[^1].Time, Is.EqualTo(scene.Duration.Value - new MediaTime(1)));
        });
    }

    [Test]
    public void Explicit_shots_reject_out_of_range_non_finite_and_duplicate_times()
    {
        var scene = new Scene(16, 9, "validate") { Duration = { Value = MediaTime.FromSeconds(5) } };

        Assert.Multiple(() =>
        {
            Assert.That(
                Assert.Throws<ReconcileException>(() =>
                    RenderTools.ResolveStoryboardFrames(scene, [new("late", 30)], timeSeconds: null, 0))!.Error.Code,
                Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(
                Assert.Throws<ReconcileException>(() =>
                    RenderTools.ResolveStoryboardFrames(scene, [new("neg", -1)], timeSeconds: null, 0))!.Error.Code,
                Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(
                Assert.Throws<ReconcileException>(() =>
                    RenderTools.ResolveStoryboardFrames(scene, [new("nan", double.NaN)], timeSeconds: null, 0))!.Error.Code,
                Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(
                Assert.Throws<ReconcileException>(() =>
                    RenderTools.ResolveStoryboardFrames(scene, [new("a", 2), new("b", 2)], timeSeconds: null, 0))!.Error.Code,
                Is.EqualTo(ErrorCode.ValidationRejected));
        });
    }

    [Test]
    public void Resolve_storyboard_frames_subdivides_explicit_shots_at_binary_points()
    {
        var scene = new Scene(16, 9, "subdivision") { Duration = { Value = MediaTime.FromSeconds(1) } };
        StoryboardShotInput[] shots =
        [
            new("left", 0),
            new("right", 1)
        ];

        RenderTools.ResolvedStoryboardFrame[] level1 = RenderTools.ResolveStoryboardFrames(scene, shots, timeSeconds: null, 1).ToArray();
        RenderTools.ResolvedStoryboardFrame[] level2 = RenderTools.ResolveStoryboardFrames(scene, shots, timeSeconds: null, 2).ToArray();
        RenderTools.ResolvedStoryboardFrame[] level3 = RenderTools.ResolveStoryboardFrames(scene, shots, timeSeconds: null, 3).ToArray();

        Assert.Multiple(() =>
        {
            AssertTimes(level1, [0, 0.5, 1]);
            AssertTimes(level2, [0, 0.25, 0.5, 0.75, 1]);
            AssertTimes(level3, [0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.875, 1]);
            Assert.That(level2.Select(frame => frame.Kind), Is.EqualTo(new[]
            {
                "shot",
                "inbetween",
                "inbetween",
                "inbetween",
                "shot"
            }));
            Assert.That(level2.Select(frame => frame.SubdivisionLevel), Is.EqualTo(new[] { 0, 2, 1, 2, 0 }));
            Assert.That(level2[1].Name, Is.EqualTo("between:left~right@L2:1/4"));
            Assert.That(level2[2].Name, Is.EqualTo("between:left~right@L1:1/2"));
            Assert.That(level2[3].Name, Is.EqualTo("between:left~right@L2:3/4"));
        });
    }

    [Test]
    public void Resolve_storyboard_frames_clamps_level_deduplicates_with_half_frame_tolerance_and_keeps_order()
    {
        var scene = new Scene(16, 9, "subdivision") { Duration = { Value = MediaTime.FromSeconds(1) } };
        StoryboardShotInput[] nearDuplicateShots =
        [
            new("left", 0),
            new("near-left", 0.010),
            new("right", 1)
        ];

        RenderTools.ResolvedStoryboardFrame[] levelMinus = RenderTools.ResolveStoryboardFrames(scene, nearDuplicateShots, timeSeconds: null, -10).ToArray();
        RenderTools.ResolvedStoryboardFrame[] levelOne = RenderTools.ResolveStoryboardFrames(scene, nearDuplicateShots, timeSeconds: null, 1).ToArray();
        RenderTools.ResolvedStoryboardFrame[] levelLarge = RenderTools.ResolveStoryboardFrames(scene, [new("left", 0), new("right", 1)], timeSeconds: null, 99).ToArray();

        Assert.Multiple(() =>
        {
            AssertTimes(levelMinus, [0, 0.010, 1]);
            Assert.That(levelMinus.Select(frame => frame.Name), Is.EqualTo(new[] { "left", "near-left", "right" }));
            AssertTimes(levelOne, [0, 0.5, 1]);
            Assert.That(levelOne.Select(frame => frame.Name), Is.EqualTo(new[]
            {
                "left",
                "between:left~right@L1:1/2",
                "right"
            }));
            AssertTimes(levelLarge, [0, 0.125, 0.25, 0.375, 0.5, 0.625, 0.75, 0.875, 1]);
            Assert.That(levelLarge.Max(frame => frame.SubdivisionLevel), Is.EqualTo(3));
        });
    }

    [Test]
    public void Resolve_storyboard_frames_uses_the_project_frame_rate_for_dedupe_tolerance()
    {
        StoryboardShotInput[] nearDuplicateShots =
        [
            new("left", 0),
            new("near-left", 0.010),
            new("right", 1)
        ];

        // At 30 fps the half-frame tolerance is ~16.7 ms, so the 10 ms-apart anchor is deduped away;
        // at 60 fps it halves to ~8.3 ms, so the same anchor survives.
        RenderTools.ResolvedStoryboardFrame[] at30 = RenderTools
            .ResolveStoryboardFrames(CreateScene(30), nearDuplicateShots, timeSeconds: null, subdivisionLevel: 1)
            .ToArray();
        RenderTools.ResolvedStoryboardFrame[] at60 = RenderTools
            .ResolveStoryboardFrames(CreateScene(60), nearDuplicateShots, timeSeconds: null, subdivisionLevel: 1)
            .ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(at30.Select(frame => frame.Name), Does.Not.Contain("near-left"));
            Assert.That(at60.Select(frame => frame.Name), Does.Contain("near-left"));
        });

        static Scene CreateScene(int frameRate)
        {
            return new Scene(16, 9, "frame-rate")
            {
                Duration = { Value = MediaTime.FromSeconds(1) },
                FrameRate = { Value = new Rational(frameRate) },
            };
        }
    }

    [Test]
    public void Resolve_frame_sample_times_rejects_an_explicit_list_with_fewer_than_two_distinct_times()
    {
        var scene = new Scene(16, 9, "quality") { Duration = { Value = MediaTime.FromSeconds(4) } };

        Assert.Multiple(() =>
        {
            Assert.That(() => RenderTools.ResolveFrameSampleTimes(scene, [1.0], sampleCount: 4),
                Throws.TypeOf<ReconcileException>());
            Assert.That(() => RenderTools.ResolveFrameSampleTimes(scene, [1.0, 1.0], sampleCount: 4),
                Throws.TypeOf<ReconcileException>());
            // An omitted list still falls back to auto-generated samples.
            Assert.That(RenderTools.ResolveFrameSampleTimes(scene, null, sampleCount: 4), Has.Count.EqualTo(4));
        });
    }

    [Test]
    public void Resolve_storyboard_frames_subdivides_auto_derived_element_midpoints()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateStaticStoryboardScene(workspace);

        RenderTools.ResolvedStoryboardFrame[] frames = RenderTools.ResolveStoryboardFrames(scene, null, timeSeconds: null, 1).ToArray();

        Assert.Multiple(() =>
        {
            AssertTimes(frames, [0.5, 1.0, 1.5, 2.0, 2.5]);
            Assert.That(frames.Select(frame => frame.Name), Is.EqualTo(new[]
            {
                "opening",
                "between:opening~middle@L1:1/2",
                "middle",
                "between:middle~closing@L1:1/2",
                "closing"
            }));
            Assert.That(frames.Select(frame => frame.Kind), Is.EqualTo(new[]
            {
                "shot",
                "inbetween",
                "shot",
                "inbetween",
                "shot"
            }));
        });
    }

    [Test]
    public void Resolve_storyboard_frames_time_seconds_override_auto_detection_and_subdivide()
    {
        string workspace = TestWorkspace.CreateDirectory();
        var scene = new Scene(320, 180, "single-shot")
        {
            Duration = { Value = MediaTime.FromSeconds(6) },
            Uri = new Uri(Path.Combine(workspace, "Scene.scene"))
        };
        AddColorRectElement(scene, workspace, "continuous", MediaTime.Zero, MediaTime.FromSeconds(6), 320, 180, Colors.Red);

        RenderTools.ResolvedStoryboardFrame[] frames = RenderTools.ResolveStoryboardFrames(
            scene,
            shots: null,
            timeSeconds: [0.2, 2.7, 5.9],
            subdivisionLevel: 1).ToArray();

        Assert.Multiple(() =>
        {
            AssertTimes(frames, [0.2, 1.45, 2.7, 4.3, 5.9]);
            Assert.That(frames.Select(frame => frame.Name), Is.EqualTo(new[]
            {
                "t:0.2",
                "between:t:0.2~t:2.7@L1:1/2",
                "t:2.7",
                "between:t:2.7~t:5.9@L1:1/2",
                "t:5.9"
            }));
            Assert.That(frames.Select(frame => frame.Kind), Is.EqualTo(new[]
            {
                "shot",
                "inbetween",
                "shot",
                "inbetween",
                "shot"
            }));
        });
    }

    [TestCaseSource(nameof(InvalidStoryboardTimeCases))]
    public async Task Render_storyboard_rejects_invalid_time_seconds(double[] timeSeconds, string expectedMessage)
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateStaticStoryboardScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            timeSeconds: timeSeconds,
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "invalid-times",
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Target, Is.EqualTo("timeSeconds"));
            Assert.That(result.Error.Message, Does.Contain(expectedMessage));
            Assert.That(Directory.Exists(Path.Combine(workspace, "storyboards")), Is.False);
        });
    }

    [Test]
    public async Task Render_storyboard_rejects_time_seconds_above_frame_count_cap()
    {
        string workspace = TestWorkspace.CreateDirectory();
        var scene = new Scene(16, 9, "too-many-times") { Duration = { Value = MediaTime.FromSeconds(60) } };
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        double[] timeSeconds = Enumerable.Range(0, 49).Select(index => (double)index).ToArray();
        CallToolResult call = await tools.RenderStoryboard(
            timeSeconds: timeSeconds,
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "too-many-times",
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Target, Is.EqualTo("timeSeconds"));
            Assert.That(result.Error.Message, Does.Contain("48"));
            Assert.That(result.Error.Hint, Does.Contain("fewer timeSeconds"));
            Assert.That(Directory.Exists(Path.Combine(workspace, "storyboards")), Is.False);
        });
    }

    [Test]
    public async Task Render_storyboard_explicit_shots_writes_contact_sheet_and_visibility_analysis_without_motion_output()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateStaticStoryboardScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            shots: [
                new StoryboardShotInput("opening", 0.5),
                new StoryboardShotInput("detail", 1.5)
            ],
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "explicit",
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        Assert.Multiple(() =>
        {
            Assert.That(call.Content, Has.Count.EqualTo(1));
            Assert.That(call.Content[0], Is.TypeOf<TextContentBlock>());
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value!.Status, Is.EqualTo("completed"));
            Assert.That(result.Value.JobId, Is.Null);
            Assert.That(result.Value.Result!.Shots, Has.Count.EqualTo(2));
            Assert.That(result.Value.Result.Warnings, Is.Empty);
            Assert.That(result.Value.Result.Shots.Select(shot => shot.Kind), Has.All.EqualTo("shot"));
            Assert.That(result.Value.Result.Shots.Select(shot => shot.SubdivisionLevel), Has.All.EqualTo(0));
            Assert.That(File.Exists(result.Value.Result.ContactSheetPath), Is.True);
            Assert.That(result.Value.Result.Shots.Select(shot => shot.StillPath), Has.All.Matches<string>(File.Exists));
            Assert.That(result.Value.Result.Shots.Select(shot => shot.VisibilityAnalysis), Has.All.Not.Null);
        });
    }

    [Test]
    public async Task Render_storyboard_cut_eye_trace_measures_corner_to_corner_displacement()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateEyeTraceScene(workspace, jumpAcrossCut: true);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            shots: [
                new StoryboardShotInput("left-focal", 0.5),
                new StoryboardShotInput("right-focal", 1.5)
            ],
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "eye-trace-jump",
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        CutEyeTrace trace = result.Value!.Result!.CutEyeTrace.Single();
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(trace.LeftFrame, Is.EqualTo("left-focal"));
            Assert.That(trace.RightFrame, Is.EqualTo("right-focal"));
            Assert.That(trace.DisplacementRatio, Is.GreaterThan(0.33));
            Assert.That(trace.LeftFocalPoint.X, Is.LessThan(0.30));
            Assert.That(trace.LeftFocalPoint.Y, Is.LessThan(0.30));
            Assert.That(trace.RightFocalPoint.X, Is.GreaterThan(0.70));
            Assert.That(trace.RightFocalPoint.Y, Is.GreaterThan(0.70));
        });
    }

    [Test]
    public async Task Render_storyboard_cut_eye_trace_measures_aligned_focal_points()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateEyeTraceScene(workspace, jumpAcrossCut: false);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            shots: [
                new StoryboardShotInput("left-focal", 0.5),
                new StoryboardShotInput("aligned-focal", 1.5)
            ],
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "eye-trace-aligned",
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        CutEyeTrace trace = result.Value!.Result!.CutEyeTrace.Single();
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(trace.DisplacementRatio, Is.LessThanOrEqualTo(0.33));
        });
    }

    [Test]
    public async Task Render_storyboard_single_shot_returns_empty_cut_eye_trace()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateEyeTraceScene(workspace, jumpAcrossCut: true);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            shots: [new StoryboardShotInput("only-shot", 0.5)],
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "eye-trace-single",
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value!.Result!.CutEyeTrace, Is.Empty);
        });
    }

    [Test]
    public async Task Render_storyboard_subdivision_response_contains_inbetween_shape_and_deterministic_names()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateStaticStoryboardScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            shots: [
                new StoryboardShotInput("opening", 0.5),
                new StoryboardShotInput("detail", 1.5)
            ],
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "subdivided",
            subdivisionLevel: 2,
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        RenderStoryboardShot[] renderedShots = result.Value!.Result!.Shots.ToArray();
        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(renderedShots.Select(shot => shot.TimeSeconds), Is.EqualTo(new[] { 0.5, 0.75, 1.0, 1.25, 1.5 }).Within(0.000001));
            Assert.That(renderedShots.Select(shot => shot.Kind), Is.EqualTo(new[]
            {
                "shot",
                "inbetween",
                "inbetween",
                "inbetween",
                "shot"
            }));
            Assert.That(renderedShots.Select(shot => shot.SubdivisionLevel), Is.EqualTo(new[] { 0, 2, 1, 2, 0 }));
            Assert.That(renderedShots.Select(shot => shot.Name), Is.EqualTo(new[]
            {
                "opening",
                "between:opening~detail@L2:1/4",
                "between:opening~detail@L1:1/2",
                "between:opening~detail@L2:3/4",
                "detail"
            }));
            Assert.That(renderedShots.Select(shot => shot.StillPath), Has.All.Matches<string>(File.Exists));
            Assert.That(File.Exists(result.Value.Result.ContactSheetPath), Is.True);
        });
    }

    [Test]
    public async Task Render_storyboard_rejects_requests_above_frame_count_cap()
    {
        string workspace = TestWorkspace.CreateDirectory();
        var scene = new Scene(16, 9, "too-many") { Duration = { Value = MediaTime.FromSeconds(60) } };
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        StoryboardShotInput[] shots = Enumerable.Range(0, 49)
            .Select(index => new StoryboardShotInput($"shot-{index}", index))
            .ToArray();
        CallToolResult call = await tools.RenderStoryboard(
            shots: shots,
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "too-many",
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.False);
            Assert.That(result.Error!.Code, Is.EqualTo(ErrorCode.ValidationRejected));
            Assert.That(result.Error.Target, Is.EqualTo("subdivisionLevel"));
            Assert.That(result.Error.Message, Does.Contain("48"));
            Assert.That(result.Error.Message, Does.Contain("Lower subdivisionLevel"));
            Assert.That(Directory.Exists(Path.Combine(workspace, "storyboards")), Is.False);
        });
    }

    [Test]
    public async Task Render_storyboard_auto_derived_shots_returns_one_entry_per_element()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateStaticStoryboardScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "auto",
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(result.Value!.Status, Is.EqualTo("completed"));
            Assert.That(result.Value.Result!.Shots, Has.Count.EqualTo(scene.Children.Count));
            Assert.That(result.Value.Result.Shots.Select(shot => shot.Name), Is.EquivalentTo(scene.Children.Select(element => element.Name.Value)));
            Assert.That(result.Value.Result.Shots.Select(shot => shot.Kind), Has.All.EqualTo("shot"));
            Assert.That(result.Value.Result.Shots.Select(shot => shot.SubdivisionLevel), Has.All.EqualTo(0));
            Assert.That(File.Exists(result.Value.Result.ContactSheetPath), Is.True);
        });
    }

    [Test]
    public async Task Render_storyboard_default_basename_includes_session_id_to_avoid_collisions()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene firstScene = CreateStaticStoryboardScene(workspace);
        Scene secondScene = CreateStaticStoryboardScene(workspace);
        using var firstSession = new AgentToolkitTestSession(firstScene);
        using var secondSession = new AgentToolkitTestSession(secondScene);
        RenderTools firstTools = CreateTools(firstSession);
        RenderTools secondTools = CreateTools(secondSession);

        ToolResult<RenderStoryboardResult> first = ToolResultReader.Read<RenderStoryboardResult>(
            await firstTools.RenderStoryboard(workspace, cancellationToken: CancellationToken.None));
        ToolResult<RenderStoryboardResult> second = ToolResultReader.Read<RenderStoryboardResult>(
            await secondTools.RenderStoryboard(workspace, cancellationToken: CancellationToken.None));

        string firstFile = Path.GetFileName(first.Value!.Result!.ContactSheetPath);
        string secondFile = Path.GetFileName(second.Value!.Result!.ContactSheetPath);
        Assert.Multiple(() =>
        {
            Assert.That(first.IsSuccess, Is.True, first.Error?.Message);
            Assert.That(second.IsSuccess, Is.True, second.Error?.Message);
            Assert.That(first.Value.Result.ContactSheetPath, Is.Not.EqualTo(second.Value.Result.ContactSheetPath));
            Assert.That(firstFile, Does.Contain(firstSession.SessionId));
            Assert.That(secondFile, Does.Contain(secondSession.SessionId));
            Assert.That(firstFile, Is.Not.EqualTo("storyboard-contact-sheet.png"));
            Assert.That(secondFile, Is.Not.EqualTo("storyboard-contact-sheet.png"));
        });
    }

    [Test]
    public async Task Render_storyboard_background_returns_running_job_then_completes()
    {
        TestGpu.RequireAnyDevice();

        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateStaticStoryboardScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "bg",
            background: true,
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> started = ToolResultReader.Read<RenderStoryboardResult>(call);

        Assert.That(started.IsSuccess, Is.True, started.Error?.Message);
        Assert.That(started.Value!.Status, Is.EqualTo("running"));
        Assert.That(started.Value.JobId, Is.Not.Null.And.Not.Empty);
        Assert.That(started.Value.Result, Is.Null);

        string jobId = started.Value.JobId!;
        RenderJobSnapshot snapshot = await PollUntilTerminalAsync(tools, jobId);

        Assert.Multiple(() =>
        {
            Assert.That(snapshot.State, Is.EqualTo("completed"), snapshot.Error?.Message);
            Assert.That(snapshot.Result, Is.Not.Null);
            Assert.That(snapshot.CompletedAt, Is.Not.Null);
        });
    }

    [Test]
    public async Task Render_storyboard_return_image_content_appends_downscaled_contact_sheet()
    {
        string workspace = TestWorkspace.CreateDirectory();
        Scene scene = CreateStaticStoryboardScene(workspace);
        using var session = new AgentToolkitTestSession(scene);
        RenderTools tools = CreateTools(session);

        CallToolResult call = await tools.RenderStoryboard(
            shots: [
                new StoryboardShotInput("opening", 0.5),
                new StoryboardShotInput("detail", 1.5),
                new StoryboardShotInput("closing", 2.5)
            ],
            outputDirectory: Path.Combine(workspace, "storyboards"),
            basename: "with-image",
            returnImageContent: true,
            cancellationToken: CancellationToken.None);
        ToolResult<RenderStoryboardResult> result = ToolResultReader.Read<RenderStoryboardResult>(call);
        ImageContentBlock image = call.Content.OfType<ImageContentBlock>().Single();
        using SKBitmap bitmap = Decode(image);

        Assert.Multiple(() =>
        {
            Assert.That(result.IsSuccess, Is.True, result.Error?.Message);
            Assert.That(call.Content.OfType<TextContentBlock>(), Has.Exactly(1).Items);
            Assert.That(image.MimeType, Is.EqualTo("image/png"));
            Assert.That(Math.Max(bitmap.Width, bitmap.Height), Is.LessThanOrEqualTo(ImagePreviewEncoder.DefaultMaxLongEdge));
            Assert.That(File.Exists(result.Value!.Result!.ContactSheetPath), Is.True);
        });
    }

    [Test]
    public async Task Render_storyboard_keeps_stills_full_size_and_scales_the_contact_sheet_cells_to_960_wide()
    {
        string workspace = TestWorkspace.CreateDirectory();
        var scene = new Scene(1920, 1080, "full-hd")
        {
            Duration = { Value = MediaTime.FromSeconds(3) },
