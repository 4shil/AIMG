using System.Globalization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.AgentToolkit.Tools;
using Beutl.Audio;
using Beutl.Composition;
using Beutl.Editor;
using Beutl.Editor.Services;
using Beutl.Engine;
using Beutl.Graphics;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Shapes;
using Beutl.Graphics3D;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Threading;

namespace Beutl.AgentToolkit.Rendering;

// Sweeps a scene for objective layout, timing, and audio measurements. Findings are questions for the agent to
// judge, not rules: no score and no pass/fail verdict is produced.
public sealed partial class SceneCheckAnalyzer(DecoderRegistry decoders)
{
    private const double FrameTolerancePixels = 0.5;
    private const double OverlapTolerancePixels = 1.0;
    private const double Epsilon = 0.001;
    private const int MaxGapSamples = 32;
    private const int MaxOverlapPairChecks = 200_000;
    private const int MaxOverlapRuns = 256;

    private const string UnmeasuredReason =
        "The text bounds could not be measured at any rendered sample.";
    private const string SceneDrawableReason =
        "Text inside a referenced SceneDrawable is not inspected for bounds or reading time.";
    private const string FrameSizedReason =
        "An effect on the text, such as TransformEffect with ApplyToTarget or DelayAnimationEffect, has no bounds until it draws, so the text measures as large as the whole frame; text_bounds and text_overlap skip the samples where it does.";

    private static readonly string[] s_renderChecks =
    [
        SceneCheckCategories.TextBounds,
        SceneCheckCategories.TextOverlap,
        SceneCheckCategories.BlankFrames,
        SceneCheckCategories.FlatFrames,
        SceneCheckCategories.ContentDips,
        SceneCheckCategories.Flashes,
        SceneCheckCategories.StaticStretches,
        SceneCheckCategories.OpeningMotion
    ];

    public async ValueTask<CheckSceneResponse> AnalyzeAsync(
        Scene scene,
        SceneCheckOptions options,
        FontManager fonts,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scene);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(fonts);

        PixelSize frameSize = scene.FrameSize.Value;
        IReadOnlyList<string> checks = ResolveChecks(options);
        var enabledChecks = new HashSet<string>(checks, StringComparer.Ordinal);
        IReadOnlySet<Guid> ignoreIds = options.IgnoreIds ?? new HashSet<Guid>();

        double sampleInterval = double.IsFinite(options.SampleIntervalSeconds) && options.SampleIntervalSeconds > 0
            ? options.SampleIntervalSeconds
            : 0.25;
        double sceneDuration = Math.Max(0, scene.Duration.Value.ToSeconds());
        double windowStart = double.IsFinite(options.StartSeconds) ? Math.Max(0, options.StartSeconds) : 0;
        double windowEnd = options.DurationSeconds is { } requestedDuration
                           && double.IsFinite(requestedDuration)
                           && requestedDuration > 0
            ? Math.Min(sceneDuration, windowStart + requestedDuration)
            : sceneDuration;
        if (windowEnd < windowStart) windowEnd = windowStart;

        double titleSafeScale = double.IsFinite(options.TitleSafeScale) && options.TitleSafeScale > 0
            ? Math.Min(options.TitleSafeScale, 1.0)
            : 0.9;
        double safeWidth = frameSize.Width * titleSafeScale;
        double safeHeight = frameSize.Height * titleSafeScale;
        double safeLeft = (frameSize.Width - safeWidth) / 2;
        double safeTop = (frameSize.Height - safeHeight) / 2;
        var titleSafeBounds = new ObjectBoundsRect(
            Round(safeLeft),
            Round(safeTop),
            Round(safeLeft + safeWidth),
            Round(safeTop + safeHeight),
            Round(safeWidth),
            Round(safeHeight));

        if (scene.Duration.Value <= MediaTime.Zero)
        {
            return new CheckSceneResponse(
                SchemaVersion.Current,
                scene.Id.Value.ToString(),
                frameSize.Width,
                frameSize.Height,
                titleSafeBounds,
                new SceneCheckTimeRange(Round(windowStart), Round(windowStart)),
                Round(sampleInterval),
                0,
                checks,
                [],
                [],
                ["Scene has zero duration."]);
        }

        int maxSamples = Math.Max(1, options.MaxSamples);
        bool includeGapSamples = enabledChecks.Contains(SceneCheckCategories.BlankFrames);
        SamplePlan samplePlan = CreateSamplePlan(
            scene,
            windowStart,
            windowEnd,
            sampleInterval,
            maxSamples,
            includeGapSamples,
            scene.Duration.Value);

        var findings = new List<SceneCheckFinding>();
        var unmeasured = new List<SceneCheckUnmeasuredObject>();
        var warnings = new List<string>();
        var completedChecks = new List<string>(checks);
        SceneCheckMotionEasings? motionEasings = null;
        SceneCheckOpeningMotion? openingMotion = null;
        SceneCheckRhythmAlignment? rhythmAlignment = null;

        bool wantsTextBounds = enabledChecks.Contains(SceneCheckCategories.TextBounds);
        bool wantsTextOverlap = enabledChecks.Contains(SceneCheckCategories.TextOverlap);
        bool wantsBlankFrames = enabledChecks.Contains(SceneCheckCategories.BlankFrames);
        bool wantsStaticStretches = enabledChecks.Contains(SceneCheckCategories.StaticStretches);
        bool wantsFlatFrames = enabledChecks.Contains(SceneCheckCategories.FlatFrames);
        bool wantsContentDips = enabledChecks.Contains(SceneCheckCategories.ContentDips);
        bool wantsTransitions = wantsFlatFrames || wantsContentDips;
        bool wantsFlashes = enabledChecks.Contains(SceneCheckCategories.Flashes) && windowEnd > windowStart;
        double transitionMaxSeconds = double.IsFinite(options.TransitionMaxSeconds) && options.TransitionMaxSeconds > 0
            ? options.TransitionMaxSeconds
            : 1.0;
        bool wantsOpening = enabledChecks.Contains(SceneCheckCategories.OpeningMotion);
        if (wantsOpening && windowStart != 0)
        {
            wantsOpening = false;
            completedChecks.Remove(SceneCheckCategories.OpeningMotion);
            warnings.Add(
                $"opening_motion measures the scene's opening and runs only when the checked window starts at 0; skipped for the window starting at {N(windowStart)} s.");
        }

        bool wantsRhythm = enabledChecks.Contains(SceneCheckCategories.RhythmAlignment);

        double openingSeconds = double.IsFinite(options.OpeningSeconds)
                                && options.OpeningSeconds is > 0 and <= 10
            ? options.OpeningSeconds
            : 2.0;
        double openingLength = Math.Min(openingSeconds, windowEnd);
        (List<MediaTime> openingTimes, double openingInterval) = wantsOpening
            ? CreateOpeningSamplePlan(scene, openingLength)
            : ([], 0);
        if (wantsOpening && openingTimes.Count < 2)
        {
            wantsOpening = false;
            completedChecks.Remove(SceneCheckCategories.OpeningMotion);
            warnings.Add(
                $"opening_motion needs at least two frame samples in the opening; {openingTimes.Count} sample(s) were available.");
        }

        bool needsMainSweep = (wantsTextBounds || wantsTextOverlap || wantsBlankFrames || wantsStaticStretches
                               || wantsTransitions)
                              && samplePlan.Times.Count > 0;
        bool needsOpeningSweep = wantsOpening && openingTimes.Count >= 2;
        int renderedSampleCount = 0;

        var visibleTexts = new HashSet<TextKey>();
        var measurements = new List<IReadOnlyList<MeasuredText>>();
        var coverage = new List<FrameCoverage>();
        var changedRatios = new List<double>();

        if (needsMainSweep || needsOpeningSweep || wantsFlashes)
        {
            bool gpuOnlyContent = StillRenderer.ContainsGpuOnlyContent(scene, null);
            if (gpuOnlyContent && !await StillRenderer.Has3DGraphicsContextAsync(cancellationToken).ConfigureAwait(false))
            {
                string[] skippedChecks = [.. completedChecks.Where(s_renderChecks.Contains)];
                completedChecks.RemoveAll(s_renderChecks.Contains);
                string gpuWarning =
                    $"The scene contains 3D content, but no GPU context with 3D rendering support is available; skipped render checks: {string.Join(", ", skippedChecks)}.";
                warnings.Add(gpuWarning);
                if (wantsTextBounds || wantsTextOverlap)
                {
                    CollectVisibleTexts(scene, windowStart, windowEnd, fonts, ignoreIds, visibleTexts, unmeasured);
                    foreach (TextKey text in visibleTexts)
                    {
                        unmeasured.Add(new SceneCheckUnmeasuredObject(
                            text.ElementId, text.ObjectId, nameof(TextBlock), gpuWarning));
                    }
                }
            }
            else
            {
                if (needsMainSweep)
                {
                    renderedSampleCount = samplePlan.Times.Count;
                    SweepResult sweep = await SweepAsync(
                        scene,
                        samplePlan.Times,
                        options,
                        fonts,
                        ignoreIds,
                        wantsTextBounds || wantsTextOverlap,
                        wantsBlankFrames || wantsStaticStretches || wantsTransitions,
                        wantsStaticStretches || wantsTransitions,
                        wantsTransitions,
                        cancellationToken).ConfigureAwait(false);

                    measurements = sweep.Measurements;
                    coverage = sweep.Coverage;
                    changedRatios = sweep.ChangedRatios;
                    warnings.AddRange(sweep.Warnings);
                    unmeasured.AddRange(sweep.Unmeasured);
                    visibleTexts.UnionWith(sweep.VisibleTexts);

                    if (wantsTextBounds)
                    {
                        AddTextBoundsFindings(
                            findings,
                            measurements,
                            samplePlan.Times,
                            frameSize,
                            safeLeft,
                            safeTop,
                            safeWidth,
                            safeHeight);
                    }

                    if (wantsTextOverlap)
                    {
                        AddTextOverlapFindings(findings, warnings, measurements, samplePlan.Times, frameSize);
                    }

                    if (wantsTransitions)
                    {
                        await AddTransitionFindingsAsync(
                            scene,
                            samplePlan.Times,
                            sweep,
                            options,
                            fonts,
                            ignoreIds,
                            wantsFlatFrames,
                            wantsContentDips,
                            wantsBlankFrames,
                            transitionMaxSeconds,
                            findings,
                            warnings,
                            cancellationToken).ConfigureAwait(false);
                    }

                    if (wantsTextBounds || wantsTextOverlap)
                    {
                        var measuredKeys = measurements
                            .SelectMany(items => items)
                            .Select(item => item.Key)
                            .ToHashSet();
                        foreach (TextKey text in visibleTexts)
                        {
                            if (!measuredKeys.Contains(text))
                            {
                                unmeasured.Add(new SceneCheckUnmeasuredObject(
                                    text.ElementId, text.ObjectId, nameof(TextBlock), UnmeasuredReason));
                            }
                        }
                    }
                }

                if (needsOpeningSweep)
                {
                    SweepResult openingSweep = await SweepAsync(
                        scene,
                        openingTimes,
                        options,
                        fonts,
                        ignoreIds,
                        false,
                        false,
                        true,
                        false,
                        cancellationToken).ConfigureAwait(false);
                    warnings.AddRange(openingSweep.Warnings);
                    (IReadOnlyList<SceneCheckFinding> openingFindings, SceneCheckOpeningMotion openingSummary) =
                        BuildOpeningMotion(
                            openingTimes,
                            openingSweep.ChangedRatios,
                            openingLength,
                            openingInterval,
                            options);
                    findings.AddRange(openingFindings);
                    openingMotion = openingSummary;
                }

                if (wantsFlashes)
                {
                    await AddFlashFindingsAsync(
                        scene, windowStart, windowEnd, options, fonts, findings, warnings,
                        cancellationToken).ConfigureAwait(false);
                }
            }
        }

        if (enabledChecks.Contains(SceneCheckCategories.ReadingTime))
        {
            AddReadingTimeFindings(
                findings,
                unmeasured,
                scene,
                windowStart,
                windowEnd,
                sceneDuration,
                fonts,
                ignoreIds);
        }

        if (wantsBlankFrames)
        {
            AddBlankFrameFindings(findings, coverage, samplePlan.Times, windowStart);
        }

        if (wantsStaticStretches)
        {
            AddStaticStretchFindings(
                findings,
                coverage,
                changedRatios,
                samplePlan.Times,
                options.StaticStretchMinSeconds,
                options.StaticChangedPixelRatioThreshold);
        }

        if (enabledChecks.Contains(SceneCheckCategories.MotionEasings))
        {
            (IReadOnlyList<SceneCheckFinding> motionFindings,
                IReadOnlyList<string> motionWarnings,
                SceneCheckMotionEasings motionSummary) = AnalyzeMotionEasings(
                    scene,
                    windowStart,
                    windowEnd,
                    options,
                    ignoreIds,
                    cancellationToken);
            findings.AddRange(motionFindings);
            warnings.AddRange(motionWarnings);
            motionEasings = motionSummary;
        }

        if (wantsRhythm)
        {
            RhythmCheckResult rhythmResult = await AnalyzeRhythmAsync(
                scene,
                windowStart,
                windowEnd,
                options,
                fonts,
                ignoreIds,
                cancellationToken).ConfigureAwait(false);
            warnings.AddRange(rhythmResult.Warnings);
            if (rhythmResult.Ran)
            {
                findings.AddRange(rhythmResult.Findings);
                rhythmAlignment = rhythmResult.Summary;
            }
            else
            {
                completedChecks.Remove(SceneCheckCategories.RhythmAlignment);
            }
        }

        if (enabledChecks.Contains(SceneCheckCategories.Audio))
        {
            (IReadOnlyList<SceneCheckFinding> audioFindings, IReadOnlyList<string> audioWarnings) =
                await AnalyzeAudioAsync(
                    scene,
                    windowStart,
                    windowEnd,
                    options,
                    fonts,
                    ignoreIds,
                    cancellationToken).ConfigureAwait(false);
            findings.AddRange(audioFindings);
            warnings.AddRange(audioWarnings);
        }

        SceneCheckFinding[] orderedFindings =
        [
            .. findings
                .OrderBy(item => item.TimeRange.StartSeconds)
                .ThenBy(item => item.Code, StringComparer.Ordinal)
                .ThenBy(item => item.ElementId, StringComparer.Ordinal)
        ];
        SceneCheckUnmeasuredObject[] orderedUnmeasured =
        [
            .. unmeasured
                .DistinctBy(item => (item.ElementId, item.ObjectId))
                .OrderBy(item => item.ElementId, StringComparer.Ordinal)
                .ThenBy(item => item.ObjectId, StringComparer.Ordinal)
        ];
        string[] orderedWarnings = [.. warnings.Distinct(StringComparer.Ordinal)];

        return new CheckSceneResponse(
            SchemaVersion.Current,
            scene.Id.Value.ToString(),
            frameSize.Width,
            frameSize.Height,
            titleSafeBounds,
            new SceneCheckTimeRange(Round(windowStart), Round(windowEnd)),
            Round(samplePlan.EffectiveInterval),
            renderedSampleCount,
            completedChecks,
            orderedFindings,
            orderedUnmeasured,
            orderedWarnings)
        {
            MotionEasings = motionEasings,
            OpeningMotion = openingMotion,
            RhythmAlignment = rhythmAlignment
        };
    }

    private static IReadOnlyList<string> ResolveChecks(SceneCheckOptions options)
    {
        bool hasRhythmSource = options.RhythmElementId.HasValue
                               || !string.IsNullOrWhiteSpace(options.RhythmAudioPath);
        IReadOnlyList<string> available = hasRhythmSource
            ? SceneCheckCategories.All
            : [.. SceneCheckCategories.All.Where(check => check != SceneCheckCategories.RhythmAlignment)];
        if (options.Checks is not { Count: > 0 })
        {
            return available;
        }

        var requested = new HashSet<string>(options.Checks, StringComparer.Ordinal);
        return [.. available.Where(requested.Contains)];
    }

    private static SamplePlan CreateSamplePlan(
        Scene scene,
        double windowStart,
        double windowEnd,
        double sampleIntervalSeconds,
        int maxSamples,
        bool includeGapSamples,
        MediaTime sceneDuration)
    {
        double windowDuration = Math.Max(0, windowEnd - windowStart);
        double effectiveInterval = Math.Max(
            sampleIntervalSeconds,
            windowDuration / Math.Max(1, maxSamples - 1));

        var times = new List<MediaTime>(maxSamples + MaxGapSamples);
        AddTime(windowStart);
        if (windowDuration > 0)
        {
            for (int index = 1; index < maxSamples; index++)
            {
                double seconds = windowStart + (index * effectiveInterval);
                if (seconds > windowEnd + 1e-9) break;
                AddTime(seconds);
            }
        }

        if (includeGapSamples)
        {
            int gapAdded = 0;
            foreach (double gapSample in FindTimelineGapSamples(scene, windowStart, windowEnd))
            {
                if (gapAdded >= MaxGapSamples) break;
                if (AddTime(gapSample)) gapAdded++;
            }
        }

        MediaTime windowStartTime = MediaTime.FromSeconds(windowStart);
        MediaTime windowEndTime = MediaTime.FromSeconds(windowEnd);
        MediaTime lastRenderable = sceneDuration - new MediaTime(1);
        MediaTime lastInWindow = windowEndTime > windowStartTime
            ? windowEndTime - new MediaTime(1)
            : windowStartTime;
        MediaTime upperBound = lastInWindow < lastRenderable ? lastInWindow : lastRenderable;
        MediaTime[] normalized =
        [
            .. times
                .Select(time => time > upperBound ? upperBound : time < windowStartTime ? windowStartTime : time)
                .Distinct()
                .OrderBy(time => time)
        ];
        return new SamplePlan(normalized, effectiveInterval);

        bool AddTime(double seconds)
        {
            MediaTime time = MediaTime.FromSeconds(seconds);
            if (times.Contains(time)) return false;
            times.Add(time);
            return true;
        }
    }

    private static IEnumerable<double> FindTimelineGapSamples(Scene scene, double windowStart, double windowEnd)
    {
        var intervals = new List<(double Start, double End)>();
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value
                || !element.IsVisibleInOutput.Value
                || !HasVisualObject(element))
            {
                continue;
            }

            double start = scene.ToWindowTime(element.Range.Start).ToSeconds();
            double end = scene.ToWindowTime(element.Range.End).ToSeconds();
            start = Math.Max(windowStart, start);
            end = Math.Min(windowEnd, end);
            if (end > start) intervals.Add((start, end));
        }

        intervals.Sort(static (left, right) =>
        {
            int byStart = left.Start.CompareTo(right.Start);
            return byStart != 0 ? byStart : left.End.CompareTo(right.End);
        });

        var merged = new List<(double Start, double End)>();
        foreach ((double start, double end) in intervals)
        {
            if (merged.Count > 0 && start <= merged[^1].End + Epsilon)
            {
                if (end > merged[^1].End) merged[^1] = (merged[^1].Start, end);
            }
            else
            {
                merged.Add((start, end));
            }
        }

        for (int index = 0; index + 1 < merged.Count; index++)
        {
            double gapStart = merged[index].End;
            double gapEnd = merged[index + 1].Start;
            if (gapEnd - gapStart <= Epsilon) continue;

            // Sample the gap midpoint and both neighboring cuts so short edge cuts remain visible neighbors.
            yield return (gapStart + gapEnd) / 2;
            double beforeMargin = Math.Min(0.01, (merged[index].End - merged[index].Start) / 2);
            yield return Math.Max(merged[index].Start, gapStart - beforeMargin);
            double afterMargin = Math.Min(0.01, (merged[index + 1].End - merged[index + 1].Start) / 2);
            yield return Math.Min(merged[index + 1].End - 1e-4, gapEnd + afterMargin);
        }
    }

    private static bool HasVisualObject(Element element)
        => element.Objects.Any(static obj => obj.IsEnabled.Value && obj is Drawable or Object3D or PortalObject);

    private static readonly TimeSpan s_sweepSlice = TimeSpan.FromMilliseconds(30);

    private async ValueTask<SweepResult> SweepAsync(
        Scene scene,
        IReadOnlyList<MediaTime> sampleTimes,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        bool collectText,
        bool collectCoverage,
        bool compareFrames,
        bool measureDetail,
        CancellationToken cancellationToken)
    {
        float renderScale = float.IsFinite(options.RenderScale) && options.RenderScale > 0
            ? options.RenderScale
            : 1f;
        int foregroundLumaThreshold = Math.Clamp(options.ForegroundLumaThreshold, 0, byte.MaxValue);
        bool needsSnapshot = collectCoverage || compareFrames || measureDetail;

        var result = new SweepResult();
        SceneRenderer? renderer = null;
        Bitmap? previousBitmap = null;
        Bitmap? currentBitmap = null;
        MediaTime previousTime = default;
        // The snapshot is not edited while it is swept, so it is walked for its graphs once.
        IReadOnlyList<(EngineObject Owner, Beutl.NodeGraph.GraphModel Root)>? graphRoots = null;
        var seenFailures = new HashSet<string>(StringComparer.Ordinal);
        int index = 0;

        try
        {
            // One slice of samples per operation on the render thread, so that preview renders queued meanwhile run
            // between the slices instead of waiting for the whole sweep.
            while (index < sampleTimes.Count)
            {
                await RenderThread.Dispatcher.InvokeAsync(() =>
                {
                    renderer ??= ExportRendererFactory.Create(scene, fonts, decoders, renderScale);
                    long sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
                    do
                    {
                        RenderSample(renderer, sampleTimes[index]);
                        index++;
                    } while (index < sampleTimes.Count
                             && System.Diagnostics.Stopwatch.GetElapsedTime(sliceStart) < s_sweepSlice);
                }, ct: cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            if (renderer is not null || previousBitmap is not null || currentBitmap is not null)
            {
                // The renderer belongs to the render thread.
                await RenderThread.Dispatcher.InvokeAsync(() =>
                {
                    currentBitmap?.Dispose();
                    previousBitmap?.Dispose();
                    renderer?.Dispose();
                }).ConfigureAwait(false);
            }
        }

        return result;

        void RenderSample(SceneRenderer renderer, MediaTime time)
        {
            cancellationToken.ThrowIfCancellationRequested();
            MediaTime absoluteTime = scene.Start.Value + time;

            CompositionFrame frame = renderer.Compositor.EvaluateGraphics(absoluteTime);
            renderer.Render(frame);

            graphRoots ??= NodeGraphDiagnostics.ListGraphRoots(scene);
            foreach (string failure in NodeGraphDiagnostics.CollectRenderFailures(graphRoots))
            {
                if (seenFailures.Add(failure)) result.Warnings.Add(failure);
            }

            if (needsSnapshot)
            {
                currentBitmap = renderer.Snapshot();
            }

            if (collectText)
            {
                var context = new CompositionContext(absoluteTime)
                {
                    Fonts = fonts,
                    Decoders = decoders
                };
                var sampleMeasurements = new List<MeasuredText>();
                foreach (Element element in scene.Children)
                {
                    if (!element.IsEnabled.Value
                        || !element.IsVisibleInOutput.Value
                        || !element.Range.Contains(absoluteTime)
                        || ignoreIds.Contains(element.Id.Value))
                    {
                        continue;
                    }

                    foreach ((TextBlock textBlock, TextKey key) in EnumerateVisibleTexts(
                                 element, context, ignoreIds, result.Unmeasured))
                    {
                        result.VisibleTexts.Add(key);
                        if (renderer.GetBoundary(textBlock, out bool unknown) is not { } bounds || !HasArea(bounds))
                        {
                            if (unknown)
                            {
                                result.Unmeasured.Add(new SceneCheckUnmeasuredObject(
                                    key.ElementId, key.ObjectId, nameof(TextBlock), FrameSizedReason));
                            }
                            continue;
                        }

                        sampleMeasurements.Add(new MeasuredText(key, textBlock.Name.Value, bounds));
                    }
                }

                result.Measurements.Add(sampleMeasurements);
            }

            if (collectCoverage && currentBitmap is not null)
            {
                StillRenderer.ForegroundCoverage measured = StillRenderer.MeasureForeground(
                    currentBitmap,
                    (r, g, b) => Math.Max(r, Math.Max(g, b)) > foregroundLumaThreshold);
                result.Coverage.Add(new FrameCoverage(measured.ForegroundPixels));
            }

            if (measureDetail && currentBitmap is not null)
            {
                result.DetailRatios.Add(MeasureDetailRatio(currentBitmap));
            }

            if (compareFrames && previousBitmap is not null && currentBitmap is not null)
            {
                MotionVariationPair pair = FrameDifferenceAnalyzer.CompareBitmaps(
                    previousTime,
                    previousBitmap,
                    absoluteTime,
                    currentBitmap,
                    options.PixelDeltaThreshold);
                result.ChangedRatios.Add(pair.ChangedPixelRatio);
            }

            previousBitmap?.Dispose();
            if (compareFrames)
            {
                previousBitmap = currentBitmap;
                previousTime = absoluteTime;
            }
            else
            {
                currentBitmap?.Dispose();
                previousBitmap = null;
            }

            currentBitmap = null;
        }
    }

    private static IEnumerable<TextBlock> EnumerateTextBlocks(
        EngineObject obj,
        CompositionContext context,
        IReadOnlySet<Guid> ignoreIds,
        Element element,
        List<SceneCheckUnmeasuredObject>? unmeasured = null,
        float parentOpacity = 1f)
    {
        if (!obj.IsEnabled.Value || ignoreIds.Contains(obj.Id.Value)) yield break;

        float opacity = parentOpacity;
        if (obj is Drawable drawable)
        {
            opacity *= drawable.Opacity.Evaluate(context) / 100f;
            if (opacity <= 0) yield break;
        }

        if (obj is SceneDrawable sceneDrawable
            && (sceneDrawable.ReferencedScene.Value is not null || sceneDrawable.ReferencedScene.HasExpression))
        {
            unmeasured?.Add(new SceneCheckUnmeasuredObject(
                element.Id.Value.ToString(),
                sceneDrawable.Id.Value.ToString(),
                nameof(SceneDrawable),
                SceneDrawableReason));
            yield break;
        }

        if (obj is TextBlock text)
        {
            yield return text;
            yield break;
        }

        IEnumerable<EngineObject> children = obj switch
        {
            DrawableGroup group => group.Children,
            DrawableDecorator decorator => decorator.Children,
            _ => []
        };
        foreach (EngineObject child in children)
        {
            foreach (TextBlock nested in EnumerateTextBlocks(child, context, ignoreIds, element, unmeasured, opacity))
            {
                yield return nested;
            }
        }
    }

    private static void CollectVisibleTexts(
        Scene scene,
        double windowStart,
        double windowEnd,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        HashSet<TextKey> texts,
        List<SceneCheckUnmeasuredObject> unmeasured)
    {
        double midpoint = (windowStart + windowEnd) / 2;
        MediaTime absoluteMidpoint = scene.Start.Value + MediaTime.FromSeconds(midpoint);
        var context = new CompositionContext(absoluteMidpoint) { Fonts = fonts };
        foreach (Element element in scene.Children)
        {
            if (!element.IsEnabled.Value
                || !element.IsVisibleInOutput.Value
                || !OverlapsWindow(scene, element, windowStart, windowEnd)
                || ignoreIds.Contains(element.Id.Value))
            {
                continue;
            }

            foreach ((TextBlock _, TextKey key) in EnumerateVisibleTexts(element, context, ignoreIds, unmeasured))
            {
                texts.Add(key);
            }
        }
    }

    // The text blocks of an element that show non-blank text at the context's time, with their keys.
    private static IEnumerable<(TextBlock Block, TextKey Key)> EnumerateVisibleTexts(
        Element element,
        CompositionContext context,
        IReadOnlySet<Guid> ignoreIds,
        List<SceneCheckUnmeasuredObject> unmeasured)
    {
        foreach (EngineObject obj in element.Objects)
        {
            foreach (TextBlock textBlock in EnumerateTextBlocks(obj, context, ignoreIds, element, unmeasured))
            {
                string? text = textBlock.Text.Evaluate(context);
                if (string.IsNullOrWhiteSpace(text)) continue;

                yield return (textBlock, new TextKey(element.Id.Value.ToString(), textBlock.Id.Value.ToString()));
            }
        }
    }

    private static void AddTextBoundsFindings(
        List<SceneCheckFinding> findings,
        IReadOnlyList<IReadOnlyList<MeasuredText>> measurements,
        IReadOnlyList<MediaTime> sampleTimes,
        PixelSize frameSize,
        double safeLeft,
        double safeTop,
        double safeWidth,
        double safeHeight)
    {
        var runs = new Dictionary<(TextKey Key, string Code), BoundsRun>();
        for (int index = 0; index < measurements.Count; index++)
        {
            var current = new Dictionary<(TextKey Key, string Code), (Rect Bounds, double Overflow)>();
            foreach (MeasuredText item in measurements[index])
            {
                Rect bounds = item.Bounds;
                bool outsideFrame = bounds.X < -FrameTolerancePixels
                                    || bounds.Y < -FrameTolerancePixels
                                    || bounds.Right > frameSize.Width + FrameTolerancePixels
                                    || bounds.Bottom > frameSize.Height + FrameTolerancePixels;
                bool outsideSafe = bounds.X < safeLeft - FrameTolerancePixels
                                   || bounds.Y < safeTop - FrameTolerancePixels
                                   || bounds.Right > safeLeft + safeWidth + FrameTolerancePixels
                                   || bounds.Bottom > safeTop + safeHeight + FrameTolerancePixels;

                if (!outsideFrame && !outsideSafe) continue;

                string code = outsideFrame
                    ? SceneCheckCodes.TextOutsideFrame
                    : SceneCheckCodes.TextOutsideTitleSafe;
                double overflow = outsideFrame
                    ? Overflow(bounds, 0, 0, frameSize.Width, frameSize.Height)
                    : Overflow(bounds, safeLeft, safeTop, safeLeft + safeWidth, safeTop + safeHeight);
                current[(item.Key, code)] = (bounds, overflow);
            }

            foreach ((TextKey Key, string Code) key in runs.Keys.Where(key => !current.ContainsKey(key)).ToArray())
            {
                Add(runs[key]);
                runs.Remove(key);
            }

            foreach (KeyValuePair<(TextKey Key, string Code), (Rect Bounds, double Overflow)> pair in current)
