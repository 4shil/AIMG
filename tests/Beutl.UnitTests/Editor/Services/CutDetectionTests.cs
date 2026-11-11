using System.Diagnostics.CodeAnalysis;
using Beutl.Audio;
using Beutl.Configuration;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Graphics;
using Beutl.Graphics3D;
using Beutl.Language;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Media.Pixel;
using Beutl.Media.Source;
using Beutl.ProjectSystem;
using Beutl.UnitTests.Engine.Graphics.Rendering;
using Beutl.UnitTests.TestInfrastructure;

namespace Beutl.UnitTests.Editor.Services;

[TestFixture]
public class CutDetectionTests
{
    private DecoderRegistry _decoders = null!;
    private CutTestDecoderInfo _decoder = null!;

    [SetUp]
    public void SetUp()
    {
        _decoders = TestMediaHelper.CreateRegistry();
        _decoder = new CutTestDecoderInfo();
        _decoders.Register(_decoder);
    }

    [TearDown]
    public void TearDown() => _decoders.Unregister(_decoder);

    private static MediaTime Seconds(double value) => MediaTime.FromSeconds(value);
    private static TimeRange Range(double start, double end) => TimeRange.FromRange(Seconds(start), Seconds(end));

    [Test]
    public async Task Detect_ThreeSolidShotsAtThirtyFps_ReportsCutsAtOneAndTwoSeconds()
    {
        using var h = new SceneHistoryHarness("cut-detection");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Has.Count.EqualTo(2));
        Assert.That(cuts[0].ToSeconds(), Is.EqualTo(1.0).Within(1.0 / 30));
        Assert.That(cuts[1].ToSeconds(), Is.EqualTo(2.0).Within(1.0 / 30));
    }

    [Test]
    public async Task Detect_TrimmedClipAtSceneSecondFive_MovesCutsToSceneTime()
    {
        using var h = new SceneHistoryHarness("cut-detection-trim");
        Element element = AddShots(h, Seconds(5), Seconds(2.5), Seconds(0.5));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Has.Count.EqualTo(2));
        Assert.That(cuts[0].ToSeconds(), Is.EqualTo(5.5).Within(1.0 / 30));
        Assert.That(cuts[1].ToSeconds(), Is.EqualTo(6.5).Within(1.0 / 30));
    }

    [Test]
    public async Task Detect_DoubleSpeed_MapsCutsToHalfSceneTime()
    {
        using var h = new SceneHistoryHarness("cut-detection-speed");
        Element element = AddShots(h, Seconds(0), Seconds(1.5), Seconds(0), speed: 200);
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None);
        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Is.EqualTo(new[] { Seconds(0.5), Seconds(1) }));
    }

    [Test]
    public async Task AnalyzeFile_WholeFile_ReportsCutsInFileTimeWithSourceFrames()
    {
        using var h = new SceneHistoryHarness("cut-detection-file");
        string path = WriteVideoFile(h, "shots.testcuts");

        CutDetectionResult result = await new CutAnalyzer(_decoders)
            .AnalyzeFileAsync(path, MediaTime.Zero, null, CancellationToken.None);
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(cuts, Has.Count.EqualTo(2));
            Assert.That(cuts[0].Time.ToSeconds(), Is.EqualTo(1.0).Within(1.0 / 30));
            Assert.That(cuts[1].Time.ToSeconds(), Is.EqualTo(2.0).Within(1.0 / 30));
            Assert.That(cuts.Select(cut => cut.SourceFrame), Is.EqualTo(new[] { 30L, 60L }));
            Assert.That(cuts.Select(cut => cut.Score), Is.All.GreaterThan(0.3));
            Assert.That(result.SampleStride, Is.EqualTo(1));
            Assert.That(result.SourceDuration, Is.EqualTo(Seconds(3)));
            Assert.That(result.SourceFrameRate, Is.EqualTo(new Rational(30, 1)));
        });
    }

    [Test]
    public async Task AnalyzeFile_Window_FindsOnlyTheCutInsideInFileTime()
    {
        using var h = new SceneHistoryHarness("cut-detection-file-window");
        string path = WriteVideoFile(h, "shots.testcuts");

        CutDetectionResult result = await new CutAnalyzer(_decoders)
            .AnalyzeFileAsync(path, Seconds(0.5), Seconds(1), CancellationToken.None);
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(result.ClipRange.Start, Is.EqualTo(Seconds(0.5)));
            Assert.That(result.ClipRange.End, Is.EqualTo(Seconds(1.5)));
            Assert.That(cuts, Has.Count.EqualTo(1));
            Assert.That(cuts[0].Time.ToSeconds(), Is.EqualTo(1.0).Within(1.0 / 30));
            Assert.That(cuts[0].SourceFrame, Is.EqualTo(30));
        });
    }

    [Test]
    public void AnalyzeFile_StartAtOrPastTheEnd_Throws([Values] bool pastEnd)
    {
        using var h = new SceneHistoryHarness("cut-detection-file-end");
        string path = WriteVideoFile(h, "shots.testcuts");
        MediaTime start = pastEnd ? Seconds(3.5) : Seconds(3);

        Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await new CutAnalyzer(_decoders).AnalyzeFileAsync(path, start, null, CancellationToken.None));
    }

    [Test]
    public async Task AnalyzeFile_LongFile_ReportsStrideAndExactSourceFrames()
    {
        int[] boundaries = [10_003, 20_007, 30_001];
        _decoder.ReaderFactory = () => new CutTestReader(frameCount: 36_000, shotStarts: boundaries);
        using var h = new SceneHistoryHarness("cut-detection-file-long");
        string path = WriteVideoFile(h, "long.testcuts");
        var analyzer = new CutAnalyzer(_decoders);

        CutDetectionResult whole = await analyzer.AnalyzeFileAsync(path, MediaTime.Zero, null, CancellationToken.None);
        IReadOnlyList<CutFrameScore> cuts = whole.GetScoredCuts(0.3, Seconds(0.5));
        CutDetectionResult window = await analyzer.AnalyzeFileAsync(path,
            Seconds(boundaries[0] / 30.0 - 0.5), Seconds(1), CancellationToken.None);
        IReadOnlyList<CutFrameScore> windowCuts = window.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(whole.SampleStride, Is.GreaterThan(1));
            Assert.That(cuts.Select(cut => cut.SourceFrame), Is.EqualTo(boundaries.Select(frame => (long)frame)));
            Assert.That(window.SampleStride, Is.EqualTo(1));
            Assert.That(windowCuts, Has.Count.EqualTo(1));
            Assert.That(windowCuts[0].SourceFrame, Is.EqualTo(boundaries[0]));
            Assert.That(windowCuts[0].Time.ToSeconds(), Is.EqualTo(boundaries[0] / 30.0).Within(1.0 / 30));
        });
    }

    [Test]
    public async Task Analyze_WithATrimmedClipWindow_MapsTimelineTimesAndSourceFrames()
    {
        using var h = new SceneHistoryHarness("cut-detection-window-trim");
        Element element = AddShots(h, Seconds(5), Seconds(2.5), Seconds(0.5));
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None,
            window: Range(6, 7));
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(result.ClipRange, Is.EqualTo(Range(6, 7)));
            Assert.That(cuts, Has.Count.EqualTo(1));
            Assert.That(cuts[0].Time.ToSeconds(), Is.EqualTo(6.5).Within(1.0 / 30));
            Assert.That(cuts[0].SourceFrame, Is.EqualTo(60));
        });
    }

    [Test]
    public async Task Analyze_WithASpeedWindow_KeepsTimelineTimesAndSourceFrames()
    {
        using var h = new SceneHistoryHarness("cut-detection-window-speed");
        Element element = AddShots(h, Seconds(0), Seconds(1.5), Seconds(0), speed: 200);
        var service = new CutDetectionService(h.History, new EditorConfig(), _decoders);

        CutDetectionResult result = await service.AnalyzeAsync(h.Scene, element, CancellationToken.None,
            window: Range(0.25, 1.25));
        IReadOnlyList<CutFrameScore> cuts = result.GetScoredCuts(0.3, Seconds(0.5));

        Assert.Multiple(() =>
        {
            Assert.That(cuts, Has.Count.EqualTo(2));
            Assert.That(cuts[0].Time.ToSeconds(), Is.EqualTo(0.5).Within(1.0 / 30));
            Assert.That(cuts[1].Time.ToSeconds(), Is.EqualTo(1.0).Within(1.0 / 30));
            Assert.That(cuts.Select(cut => cut.SourceFrame), Is.EqualTo(new[] { 30L, 60L }));
        });
    }

    [Test]
    [TestCase(false)]
    [TestCase(true)]
    public void CanAnalyze_WithAnEnabledTimeController_IsFalse(bool nested)
    {
        using var h = new SceneHistoryHarness("cut-detection-controller");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var controller = new DrawableTimeController();
        if (nested)
        {
            var group = new DrawableGroup();
            group.Children.Add(controller);
            element.Objects.Add(group);
        }
        else
        {
            element.Objects.Add(controller);
        }

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.False);
    }

    // An extrusion takes its drawables from its own children too, so a controller there retimes the video as well.
    [Test]
    public void CanAnalyze_WithAnEnabledTimeControllerInsideAnExtrusion_IsFalse()
    {
        using var h = new SceneHistoryHarness("cut-detection-controller-extrusion");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        var extrusion = new Extrusion3D();
        extrusion.Children.Add(new DrawableTimeController());
        element.Objects.Add(extrusion);

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.False);
    }

    // A 3D scene draws the drawables on its cards, so a controller there retimes the video as well.
    [Test]
    public void CanAnalyze_WithAnEnabledTimeControllerOnACardIn3DScene_IsFalse()
    {
        using var h = new SceneHistoryHarness("cut-detection-controller-card");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        element.Objects.Add(new Scene3D
        {
            Objects = { new Group3D { Children = { new DrawableObject3D { Children = { new DrawableTimeController() } } } } }
        });

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.False);
    }

    [Test]
    public void CanAnalyze_WithADisabledTimeController_IsTrue()
    {
        using var h = new SceneHistoryHarness("cut-detection-controller-disabled");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        element.Objects.Add(new DrawableTimeController { IsEnabled = { Value = false } });

        Assert.That(CutDetectionService.CanAnalyze(h.Scene, element), Is.True);
    }

    [Test]
    public void GetCuts_StrongScoreAtClipEnd_DoesNotSuppressAValidCutInsideTheClip()
    {
        var result = new CutDetectionResult(
            [
                new CutFrameScore(Seconds(2.8), 0.6),
                new CutFrameScore(Seconds(3.0), 0.95),
            ],
            Range(0, 3),
            new Rational(30, 1));

        IReadOnlyList<MediaTime> cuts = result.GetCuts(0.3, Seconds(0.5));

        Assert.That(cuts, Is.EqualTo(new[] { Seconds(2.8) }));
    }

    [Test]
    public async Task Analyze_FrameReadFailure_ShowsErrorAndOffersNoCandidates()
    {
        using var h = new SceneHistoryHarness("cut-detection-read-failure");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        _decoder.ReaderFactory = () => new CutTestReader(failAtFrame: 10);
        using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);

        await model.AnalyzeAsync();

        Assert.Multiple(() =>
        {
            Assert.That(model.CanApply.Value, Is.False);
            Assert.That(model.Candidates, Is.Empty);
            Assert.That(model.Status.Value, Does.Contain(Strings.CutDetection_NoFrames));
        });
    }

    [Test]
    public async Task Analyze_FrameReadFailure_LateProgressCallbacksDoNotOverwriteErrorStatus()
    {
        for (int i = 0; i < 20; i++)
        {
            using var h = new SceneHistoryHarness($"cut-detection-read-failure-{i}");
            Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
            _decoder.ReaderFactory = () => new CutTestReader(failAtFrame: 10);
            using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);

            await model.AnalyzeAsync();
            await Task.Delay(5);

            Assert.That(model.Status.Value, Does.Contain(Strings.CutDetection_NoFrames));
        }
    }

    [Test]
    public async Task Analyze_FailureAfterASceneEditKeepsTheStaleStatus()
    {
        using var h = new SceneHistoryHarness("cut-detection-stale-failure");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        bool edited = false;
        _decoder.ReaderFactory = () => new CutTestReader(onFrameRead: frame =>
        {
            if (frame != 0 || edited) return;
            edited = true;
            element.IsVisibleInOutput.Value = false;
            // The scene edit cancels the token, but a decoder can still report its own failure afterwards. The
            // stale message must win over that failure.
            throw new InvalidOperationException("Decoder failed after the scene changed.");
        });
        using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);

        await model.AnalyzeAsync();

        Assert.That(model.Status.Value, Is.EqualTo(Strings.CutDetection_Stale));
    }

    // Detection reads only the clip's file, so an edit elsewhere in the scene cannot change its result.
    [Test]
    public async Task Analyze_EditsThatDoNotReachTheClip_KeepTheResult()
    {
        using var h = new SceneHistoryHarness("cut-detection-unrelated-edit");
        Element element = AddShots(h, Seconds(0), Seconds(3), Seconds(0));
        Element other = h.AddElement(Seconds(4), Seconds(1), zIndex: 1);
        bool edited = false;
        _decoder.ReaderFactory = () => new CutTestReader(onFrameRead: _ =>
        {
            if (edited) return;
            edited = true;
            other.IsVisibleInOutput.Value = false;
        });
        using var model = new CutDetectionViewModel(h.Scene, element, h.History, new EditorConfig(), decoders: _decoders);

        await model.AnalyzeAsync();
        Assert.That(model.CanApply.Value, Is.True);
