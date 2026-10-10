using System.Globalization;
using Beutl.AgentToolkit.Common;
using Beutl.AgentToolkit.Reconciliation;
using Beutl.AgentToolkit.Rendering;
using Beutl.Media;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Tools;

public sealed partial class RenderTools
{
    private StoryboardRenderPlan PlanStoryboardOutputs(
        Scene scene,
        FontManager fonts,
        float renderScale,
        IReadOnlyList<ResolvedStoryboardFrame> resolvedShots,
        string normalizedDirectory,
        string safeBasename,
        bool confirmOverwrite,
        IReadOnlyList<string> unloadedWarnings)
    {
        var plannedShots = new List<(ResolvedStoryboardFrame Shot, string ResolvedPath)>(resolvedShots.Count);
        for (int i = 0; i < resolvedShots.Count; i++)
        {
            ResolvedStoryboardFrame shot = resolvedShots[i];
            string stillPath = Path.Combine(
                normalizedDirectory,
                $"{safeBasename}-shot-{i:D2}-{Math.Max(0, (long)Math.Round(shot.Time.ToSeconds() * 1000)):D8}ms.png");
            string resolvedPath = ToolPaths.ResolveForWrite(stillPath, "outputDirectory");
            destructiveGuard.EnsureOverwriteAllowed(resolvedPath, confirmOverwrite);
            plannedShots.Add((shot, resolvedPath));
        }

        string contactSheetPath = Path.Combine(normalizedDirectory, $"{safeBasename}-contact-sheet.png");
        string resolvedContactSheetPath = ToolPaths.ResolveForWrite(contactSheetPath, "outputDirectory");
        destructiveGuard.EnsureOverwriteAllowed(resolvedContactSheetPath, confirmOverwrite);
        return new StoryboardRenderPlan(
            scene,
            fonts,
            renderScale,
            plannedShots,
            resolvedContactSheetPath,
            confirmOverwrite,
            unloadedWarnings);
    }

    private async Task<StoryboardRenderOutcome> RenderStoryboardFramesAsync(
        StoryboardRenderPlan plan,
        RenderJobProgressReporter progress,
        CancellationToken token)
    {
        // Re-verify the overwrite guards at write time: background jobs are serialized, so a
        // preceding job may have created these files after the pre-flight check passed.
        foreach ((_, string plannedPath) in plan.Shots)
        {
            destructiveGuard.EnsureOverwriteAllowed(plannedPath, plan.ConfirmOverwrite);
        }

        destructiveGuard.EnsureOverwriteAllowed(plan.ContactSheetPath, plan.ConfirmOverwrite);

        var renderedShots = new List<RenderStoryboardShot>(plan.Shots.Count);
        var eyeTraceFrames = new List<StoryboardEyeTraceFrame>(plan.Shots.Count);
        var warnings = new RenderWarningSet();
        // Said before any frame's warnings so that the cap of a result cannot leave it out.
        warnings.AddRange(plan.UnloadedWarnings);

        // Each still is written on the thread pool while the next frame renders, and leaves a scaled-down copy
        // for the contact sheet, which is then drawn from memory.
        var stills = new StoryboardStillWriter(plan.Shots.Count, token);
        try
        {
            progress.Report(0, plan.Shots.Count, "rendering shots");
            foreach ((ResolvedStoryboardFrame shot, string resolvedPath) in plan.Shots)
            {
                progress.Report(renderedShots.Count, plan.Shots.Count, "rendering shots");
                RenderedFrameAnalysis? frame = await stillRenderer.RenderFrameAnalysisAsync(
                    plan.Scene,
                    shot.Time,
                    plan.RenderScale,
                    token,
                    plan.Fonts).ConfigureAwait(false);
                try
                {
                    warnings.AddRange(frame.Warnings);

                    StillFrameVisibilityAnalysis visibility = StillRenderer.AnalyzeFrameVisibility(frame.Bitmap);
                    NormalizedFocalPoint? focalPoint = string.Equals(shot.Kind, StoryboardFrameKindShot, StringComparison.Ordinal)
                        ? StillRenderer.EstimateFocalPoint(plan.Scene, frame, visibility)
                        : null;
                    var renderedShot = new RenderStoryboardShot(
                        shot.Name,
                        shot.Time.ToSeconds(),
                        resolvedPath,
                        visibility,
                        shot.Kind,
                        shot.SubdivisionLevel);
                    renderedShots.Add(renderedShot);
                    if (focalPoint is not null)
                    {
                        eyeTraceFrames.Add(new StoryboardEyeTraceFrame(
                            shot.Name,
                            focalPoint));
                    }

                    // The analysis above reads the frame, so it is handed over only now.
                    await stills.AddAsync(frame, resolvedPath, StoryboardRenderer.CreateLabel(renderedShot)).ConfigureAwait(false);
                    frame = null;
                }
                finally
                {
                    frame?.Dispose();
                }
            }

            IReadOnlyList<ContactSheetCell> cells = await stills.CompleteAsync().ConfigureAwait(false);
            progress.Report(plan.Shots.Count, plan.Shots.Count, "contact sheet");
            storyboardRenderer.RenderContactSheet(cells, StoryboardRenderer.MaxColumns, plan.ContactSheetPath);
            CutEyeTrace[] cutEyeTrace = BuildCutEyeTrace(eyeTraceFrames);
            return new StoryboardRenderOutcome(
                new RenderStoryboardResponse(plan.ContactSheetPath, renderedShots, cutEyeTrace, warnings.ToList()),
                cells,
                stills);
        }
        catch
        {
            await stills.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static CutEyeTrace[] BuildCutEyeTrace(IReadOnlyList<StoryboardEyeTraceFrame> frames)
    {
        if (frames.Count < 2)
        {
            return [];
        }

        var result = new CutEyeTrace[frames.Count - 1];
        for (int i = 1; i < frames.Count; i++)
        {
            StoryboardEyeTraceFrame left = frames[i - 1];
            StoryboardEyeTraceFrame right = frames[i];
            double dx = left.FocalPoint.X - right.FocalPoint.X;
            double dy = left.FocalPoint.Y - right.FocalPoint.Y;
            double displacement = Math.Sqrt((dx * dx) + (dy * dy)) / Math.Sqrt(2);
            double roundedDisplacement = Math.Round(displacement, 4, MidpointRounding.AwayFromZero);
            result[i - 1] = new CutEyeTrace(
                left.Name,
                right.Name,
                left.FocalPoint,
                right.FocalPoint,
                roundedDisplacement);
        }

        return result;
    }

    private static IReadOnlyList<ResolvedStoryboardShot> ResolveStoryboardShots(
        Scene scene,
        StoryboardShotInput[]? shots)
    {
        if (shots is { Length: > 0 })
        {
            // Validate explicit shots up front (finite, in-range, non-duplicate) instead of silently
            // filtering/clamping — a typo like a 30s shot in a 5s scene must fail like the
            // timeSeconds path does, not render a blank/misleading frame.
            MediaTime duration = GetEffectiveSceneDuration(scene);
            var seen = new HashSet<MediaTime>();
            var explicitShots = new List<ResolvedStoryboardShot>(shots.Length);
            for (int i = 0; i < shots.Length; i++)
            {
                MediaTime time = ResolveExplicitStoryboardTime(
                    shots[i].TimeSeconds,
                    duration,
                    seen,
                    $"shots[{i}].timeSeconds",
                    "shots");
                explicitShots.Add(new ResolvedStoryboardShot(
                    string.IsNullOrWhiteSpace(shots[i].Name) ? $"shot-{i + 1}" : shots[i].Name.Trim(),
                    time));
            }

            return explicitShots
                .OrderBy(shot => shot.Time)
                .ToArray();
        }

        ResolvedStoryboardShot[] derivedShots = scene.Children
            // Only enabled elements that overlap the visible window can render at their derived time;
            // disabled/off-window draft layers would add blank frames and burn the subdivision cap.
            .Where(element => element.IsEnabled.Value
                && element.Length.Value > MediaTime.Zero
                && element.Start.Value < scene.Start.Value + scene.Duration.Value
                && element.Start.Value + element.Length.Value > scene.Start.Value)
            .OrderBy(element => element.Start.Value)
            .ThenBy(element => element.ZIndex.Value)
            .Select(element =>
            {
                // Element.Start lives on the absolute timeline axis while shot times are
                // scene-relative (the renderer re-applies scene.Start); normalize and clamp so a
                // trimmed scene (Scene.Start > 0) does not sample past the element.
                MediaTime midpoint = element.Start.Value + new MediaTime(element.Length.Value.Flicks / 2);
                MediaTime relative = midpoint - scene.Start.Value;
                if (relative < MediaTime.Zero)
                {
                    relative = MediaTime.Zero;
                }

                relative = ClampShotToRenderableRange(relative, scene.Duration.Value);

                return new ResolvedStoryboardShot(
                    string.IsNullOrWhiteSpace(element.Name.Value) ? element.Id.Value.ToString() : element.Name.Value,
                    relative);
            })
            .GroupBy(shot => shot.Time)
            .Select(group => group.First())
            .OrderBy(shot => shot.Time)
            .ToArray();
        if (derivedShots.Length > 0)
        {
            return derivedShots;
        }

        throw new ReconcileException(new ToolError(
            ErrorCode.ValidationRejected,
            "render_storyboard requires explicit shots or at least one timeline Element."));
    }

    internal static IReadOnlyList<ResolvedStoryboardFrame> ResolveStoryboardFrames(
        Scene scene,
        StoryboardShotInput[]? shots,
        double[]? timeSeconds,
        int subdivisionLevel)
    {
        IReadOnlyList<ResolvedStoryboardShot> anchors = ResolveExplicitStoryboardTimes(scene, timeSeconds)
                                                        ?? ResolveStoryboardShots(scene, shots);
        int normalizedSubdivisionLevel = NormalizeStoryboardSubdivisionLevel(subdivisionLevel);
        if (normalizedSubdivisionLevel == 0)
        {
            return anchors
                .Select(shot => new ResolvedStoryboardFrame(
                    shot.Name,
                    shot.Time,
                    StoryboardFrameKindShot,
                    0))
                .ToArray();
        }

        MediaTime dedupeTolerance = GetStoryboardDedupeTolerance(scene.GetFrameRate());
        ResolvedStoryboardShot[] dedupedAnchors = timeSeconds is null
            ? DeduplicateStoryboardAnchors(anchors, dedupeTolerance)
            : anchors.ToArray();

        int denominator = 1 << normalizedSubdivisionLevel;
        var frames = new List<ResolvedStoryboardFrame>(dedupedAnchors.Length * denominator);
        for (int i = 0; i < dedupedAnchors.Length; i++)
        {
            ResolvedStoryboardShot left = dedupedAnchors[i];
            frames.Add(new ResolvedStoryboardFrame(
                left.Name,
                left.Time,
                StoryboardFrameKindShot,
                0));
