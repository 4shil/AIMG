using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

// flat_frames and content_dips look for frames that are half built for a moment: a wipe at full cover, a seam
// where the old content has left before the new arrives, or a card that waits empty at a scene start. Both compare
// how much of each frame holds drawn detail. A state held longer than TransitionMaxSeconds counts as a deliberate
// design, such as a one-colour title card, and is not reported.
public sealed partial class SceneCheckAnalyzer
{
    // Sum of the absolute sRGB channel deltas between neighbouring pixels above which a pixel is an edge.
    private const int DetailEdgeDeltaThreshold = 48;

    // Detail is counted in square tiles, about this many across the frame's shorter side. A tile holds detail when
    // at least this share of its pixels are edges.
    private const int DetailTilesAcrossShortSide = 30;
    private const double DetailTileEdgeRatio = 0.02;

    // A frame is flat when at most this share of its tiles hold detail.
    private const double FlatDetailRatio = 0.02;

    // A content dip holds at most this share of the detail found within the window before it and after it, and the
    // frames around it need this much detail, so that sparse designs do not dip on a stray edge.
    private const double ContentDipRatio = 0.5;
    private const double ContentDipMinReferenceRatio = 0.05;

    // Shorter dips read as part of a cut or a dissolve.
    private const double ContentDipMinSeconds = 0.2;

    // Two samples further apart than one frame are probed frame by frame when this share of the pixels changed
    // between them, or when only one of them is flat or dips. Probes are bounded per gap and per call.
    private const double TransitionProbeChangeRatio = 0.25;
    private const int MaxTransitionProbesPerGap = 8;
    private const int MaxTransitionProbeFrames = 160;

    private const string FlatFrameHint =
        "One flat colour or smooth gradient fills the frame between detailed frames, as at the full cover of a wipe or in a flash; look at these frames and shorten the cover or let the next shot show through it.";

    private const string ContentDipHint =
        "These frames show much less than the frames around them, as when the old content has left before the new arrives or a card or screen waits empty at a scene start; look at them and overlap the exit with the entrance or bring the content in sooner.";

    // Reuses the detail the main sweep measured, renders the frames the probe plan picks, and reports both checks
    // on the merged samples.
    private async ValueTask AddTransitionFindingsAsync(
        Scene scene,
        IReadOnlyList<MediaTime> sampleTimes,
        SweepResult sweep,
        SceneCheckOptions options,
        FontManager fonts,
        IReadOnlySet<Guid> ignoreIds,
        bool wantsFlatFrames,
        bool wantsContentDips,
        bool wantsBlankFrames,
        double transitionMaxSeconds,
        List<SceneCheckFinding> findings,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        List<DetailSample> samples = ToDetailSamples(sampleTimes, sweep.DetailRatios, sweep.Coverage, probe: false);
        TransitionProbePlan plan = CreateTransitionProbePlan(
            scene, samples, sweep.ChangedRatios, transitionMaxSeconds, cancellationToken);
        if (plan.Times.Count > 0)
        {
            SweepResult probeSweep = await SweepAsync(
                scene,
                plan.Times,
                options,
                fonts,
                ignoreIds,
                false,
                true,
                false,
                true,
                cancellationToken).ConfigureAwait(false);
            warnings.AddRange(probeSweep.Warnings);
            samples = MergeDetailSamples(
                samples,
                ToDetailSamples(plan.Times, probeSweep.DetailRatios, probeSweep.Coverage, probe: true));
        }

        if (plan.ProbedGaps < plan.GapCount)
        {
            warnings.Add(
                $"flat_frames and content_dips render at most {MaxTransitionProbeFrames} frames between samples and probed {plan.ProbedGaps} of {plan.GapCount} transitions; the others are measured on the sample grid only.");
        }

        double frameSeconds = MediaTime.FromFrames(1, scene.GetFrameRate()).ToSeconds();
        if (wantsFlatFrames)
        {
            AddFlatFrameFindings(findings, samples, frameSeconds, transitionMaxSeconds, wantsBlankFrames);
        }
        if (wantsContentDips) AddContentDipFindings(findings, samples, frameSeconds, transitionMaxSeconds);
    }

    // The share of the frame's tiles that hold drawn detail, from the edges between neighbouring pixels in sRGB.
    private static double MeasureDetailRatio(Bitmap bitmap)
    {
        int width = bitmap.Width;
        int height = bitmap.Height;
        if (width <= 0 || height <= 0) return 0;

        StillRenderer.LumaPixelReader reader = StillRenderer.GetLumaPixelReader(bitmap);
        int tileSize = Math.Max(4, (int)Math.Round(Math.Min(width, height) / (double)DetailTilesAcrossShortSide));
        int tilesX = (width + tileSize - 1) / tileSize;
        int tilesY = (height + tileSize - 1) / tileSize;
        var edgeCounts = new int[tilesX * tilesY];
        var upper = new int[width];
        var lower = new int[width];
        ReadRow(0, upper);

        for (int y = 0; y < height; y++)
        {
            bool hasLower = y + 1 < height;
            if (hasLower) ReadRow(y + 1, lower);

            int tileRowOffset = y / tileSize * tilesX;
            for (int x = 0; x < width; x++)
            {
                int pixel = upper[x];
                bool edge = (x + 1 < width && ColorDelta(pixel, upper[x + 1]) > DetailEdgeDeltaThreshold)
                            || (hasLower && ColorDelta(pixel, lower[x]) > DetailEdgeDeltaThreshold);
                if (edge) edgeCounts[tileRowOffset + (x / tileSize)]++;
            }

            (upper, lower) = (lower, upper);
        }

        int detailedTiles = 0;
        for (int tileY = 0; tileY < tilesY; tileY++)
        {
            int tileHeight = Math.Min(tileSize, height - (tileY * tileSize));
            for (int tileX = 0; tileX < tilesX; tileX++)
            {
                int tileWidth = Math.Min(tileSize, width - (tileX * tileSize));
                int needed = Math.Max(1, (int)Math.Ceiling(tileWidth * tileHeight * DetailTileEdgeRatio));
                if (edgeCounts[(tileY * tilesX) + tileX] >= needed) detailedTiles++;
            }
        }

        return detailedTiles / (double)(tilesX * tilesY);

        void ReadRow(int rowIndex, int[] row)
        {
            Span<byte> data = bitmap.GetRow(rowIndex);
            for (int x = 0; x < width; x++)
            {
                reader.Read(data, x * bitmap.BytesPerPixel, out byte r, out byte g, out byte b);
                row[x] = (r << 16) | (g << 8) | b;
            }
        }

        static int ColorDelta(int first, int second)
            => Math.Abs(((first >> 16) & 0xFF) - ((second >> 16) & 0xFF))
               + Math.Abs(((first >> 8) & 0xFF) - ((second >> 8) & 0xFF))
               + Math.Abs((first & 0xFF) - (second & 0xFF));
    }

    private static List<DetailSample> ToDetailSamples(
        IReadOnlyList<MediaTime> times,
        IReadOnlyList<double> detailRatios,
        IReadOnlyList<FrameCoverage> coverage,
        bool probe)
    {
        var samples = new List<DetailSample>(times.Count);
        for (int index = 0; index < times.Count && index < detailRatios.Count; index++)
        {
            bool blank = index < coverage.Count && coverage[index].ForegroundPixels == 0;
            samples.Add(new DetailSample(times[index], detailRatios[index], blank, probe));
        }

        return samples;
    }

    // Frames to render between the main samples: around samples that are flat or dip, to find where the state starts
    // and ends, then across the largest changes, where a short wipe or gap can hide between two samples.
    private static TransitionProbePlan CreateTransitionProbePlan(
        Scene scene,
        IReadOnlyList<DetailSample> samples,
        IReadOnlyList<double> changedRatios,
        double windowSeconds,
        CancellationToken cancellationToken)
    {
        int count = samples.Count;
        bool[] candidates = [.. samples.Select(IsFlat)];
        foreach (ContentDipRun run in FindContentDipRuns(samples, windowSeconds))
        {
            for (int index = run.Start; index <= run.End; index++) candidates[index] = true;
        }

        var gaps = new List<int>();
        var queued = new HashSet<int>();
        for (int index = 0; index + 1 < count; index++)
        {
            if (candidates[index] != candidates[index + 1] && queued.Add(index)) gaps.Add(index);
        }

        int pairCount = Math.Min(changedRatios.Count, count - 1);
        foreach (int index in Enumerable.Range(0, Math.Max(0, pairCount))
                     .Where(index => changedRatios[index] >= TransitionProbeChangeRatio)
                     .OrderByDescending(index => changedRatios[index])
                     .ThenBy(index => index))
        {
            if (queued.Add(index)) gaps.Add(index);
        }

        Rational rate = scene.GetFrameRate();
        var times = new List<MediaTime>();
        int probedGaps = 0;
        foreach (int gap in gaps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<MediaTime>? chosen = PickFramesBetween(
                samples[gap].Time,
                samples[gap + 1].Time,
                rate,
                MaxTransitionProbesPerGap,
                MaxTransitionProbeFrames - times.Count);
            if (chosen is null) break;

            times.AddRange(chosen);
            probedGaps++;
