using System.Diagnostics;
using System.Threading.Channels;
using Beutl.AgentToolkit.NodeGraphs;
using Beutl.Composition;
using Beutl.Engine;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Pixel;
using Beutl.Models;
using Beutl.ProjectSystem;

namespace Beutl.AgentToolkit.Rendering;

public sealed partial class SceneCheckAnalyzer
{
    // The long side of the rendered frames, and the side of a block. Both keep the 32 x 18 grid of blocks.
    private const int FlashRenderLongSide = 128;
    private const int FlashBlockSize = 4;
    private const int FlashTransitionLimit = 6;
    // Frames read back from the GPU at once, so that it draws the next frames while earlier ones transfer.
    private const int FlashMaxReadsInFlight = 8;
    // Frames read back and waiting for the block analysis, which runs beside the rendering.
    private const int FlashMaxQueuedFrames = 16;

    // WCAG 2.2 general and red flash thresholds, including the exception for fine, balanced patterns.
    // https://www.w3.org/TR/WCAG22/#dfn-general-flash-and-red-flash-thresholds
    // https://www.w3.org/WAI/WCAG22/Understanding/three-flashes-or-below-threshold.html
    private async ValueTask AddFlashFindingsAsync(
        Scene scene,
        double windowStart,
        double windowEnd,
        SceneCheckOptions options,
        FontManager fonts,
        List<SceneCheckFinding> findings,
        List<string> warnings,
        CancellationToken cancellationToken)
    {
        Rational rate = scene.GetFrameRate();
        long first = FirstFlashFrameAtOrAfter(MediaTime.FromSeconds(windowStart), rate);
        long end = FirstFlashFrameAtOrAfter(MediaTime.FromSeconds(windowEnd), rate);
        if (end <= first) return;

        int count = (int)Math.Min(end - first, Math.Max(1, options.MaxFlashFrames));
        var times = new MediaTime[count];
        for (int index = 0; index < times.Length; index++)
        {
            times[index] = MediaTime.FromFrames(first + index, rate);
        }

        double measuredEnd = windowEnd;
        if (count < end - first)
        {
            measuredEnd = MediaTime.FromFrames(first + count, rate).ToSeconds();
            warnings.Add(
                $"flashes measured the first {count} frames. Pass startSeconds and durationSeconds to check the unmeasured range from {N(measuredEnd)} to {N(windowEnd)} s.");
        }

        double areaShare = options.FlashAreaShare is > 0 and <= 1
            ? options.FlashAreaShare
            : SceneCheckOptions.DefaultFlashAreaShare;
        PixelSize size = scene.FrameSize.Value;
        float renderScale = FlashRenderLongSide / (float)Math.Max(size.Width, size.Height);
        // Without checks, the default run leaves flashes to the frames around cuts and fast keyframe changes.
        bool fastChangesOnly = options.Checks is not { Count: > 0 };
        bool[] plan = options.SkipStaticFlashFrames
            ? PlanFlashRenders(scene, times, rate, fastChangesOnly)
            : [.. Enumerable.Repeat(true, times.Length)];
        if (fastChangesOnly && options.SkipStaticFlashFrames)
        {
            int unmeasured = PlanFlashRenders(scene, times, rate).Count(static render => render)
                             - plan.Count(static render => render);
            if (unmeasured > 0)
            {
                warnings.Add(
                    $"flashes measured only the frames around cuts and fast keyframe changes, since checks was omitted; {unmeasured} more frames can differ from the frame before them through smooth motion, expressions, video or other changing content. Name flashes in checks to measure them.");
            }
        }

        var frames = new FlashFrameAnalyzer(count, areaShare);
        warnings.AddRange(await SweepFlashFramesAsync(
            scene, times, plan, renderScale, fonts, frames, cancellationToken).ConfigureAwait(false));

        // A trailing one-second window (t - 1, t] contains ceil(fps) frame instants, including at NTSC rates.
        int windowFrames = (int)Math.Min(count, Math.Ceiling(rate.ToDouble()));
        string reference = FormattableString.Invariant(
            $"WCAG 2.3.1: at most three general and three red flashes in any one second, flashing over at least {areaShare * 100:0.##} % of the frame");
        AddFlashRanges(findings, times, frames.GeneralShares, windowFrames, measuredEnd, "general", reference);
        AddFlashRanges(findings, times, frames.RedShares, windowFrames, measuredEnd, "red", reference);
    }

    // Renders the planned frames and hands each to the analysis in order. The GPU reads are not waited for one by
    // one: up to FlashMaxReadsInFlight frames are in flight, and the block analysis runs on its own thread beside the
    // rendering. Frames the plan leaves out equal the frame before them and add no transition.
    // The rendering runs in slices on the render thread, so that preview renders queued meanwhile run between them.
    private async ValueTask<List<string>> SweepFlashFramesAsync(
        Scene scene,
        MediaTime[] times,
        bool[] plan,
        float renderScale,
        FontManager fonts,
        FlashFrameAnalyzer analyzer,
        CancellationToken cancellationToken)
    {
        var warnings = new List<string>();
        int[] frames = [.. Enumerable.Range(0, times.Length).Where(index => plan[index])];
        // Read requests in the order they were made, and frames read back that the analysis has not taken yet.
        var reads = new Queue<(int Index, Task<Bitmap> Read)>();
        var finished = new Queue<(int Index, Bitmap Frame)>();
        Channel<(int Index, Bitmap Frame)> queue = Channel.CreateBounded<(int Index, Bitmap Frame)>(
            new BoundedChannelOptions(FlashMaxQueuedFrames) { SingleReader = true, SingleWriter = true });
        Task measuring = Task.Run(async () =>
        {
            try
            {
                await foreach ((int index, Bitmap frame) in queue.Reader.ReadAllAsync().ConfigureAwait(false))
                {
                    using (frame)
                    {
                        analyzer.Measure(index, frame);
                    }
                }
            }
            catch (Exception ex)
            {
                // The writer waits for room in the queue, so it is told why nothing will take more.
                queue.Writer.TryComplete(ex);
                throw;
            }
        }, CancellationToken.None);

        SceneRenderer? renderer = null;
        IReadOnlyList<(EngineObject Owner, Beutl.NodeGraph.GraphModel Root)>? graphRoots = null;
        var seenFailures = new HashSet<string>(StringComparer.Ordinal);
        int next = 0;
        try
        {
            while (next < frames.Length || reads.Count > 0 || finished.Count > 0)
            {
                if (next < frames.Length && reads.Count < FlashMaxReadsInFlight)
                {
                    await RenderThread.Dispatcher.InvokeAsync(() =>
                    {
                        renderer ??= ExportRendererFactory.Create(scene, fonts, decoders, renderScale);
                        long sliceStart = Stopwatch.GetTimestamp();
                        do
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int index = frames[next++];
                            CompositionFrame frame = renderer.Compositor.EvaluateGraphics(scene.FromWindowTime(times[index]));
                            renderer.Render(frame);

                            graphRoots ??= NodeGraphDiagnostics.ListGraphRoots(scene);
                            foreach (string failure in NodeGraphDiagnostics.CollectRenderFailures(graphRoots))
                            {
                                if (seenFailures.Add(failure)) warnings.Add(failure);
                            }

                            reads.Enqueue((index, renderer.SnapshotAsync(drainReclaimOnCompletion: true)));
                            // A read the GPU finished meanwhile makes room for the next frame.
                            while (reads.TryPeek(out (int Index, Task<Bitmap> Read) head)
                                   && head.Read.IsCompletedSuccessfully)
                            {
                                reads.Dequeue();
                                finished.Enqueue((head.Index, head.Read.Result));
                            }
                        } while (next < frames.Length
                                 && reads.Count < FlashMaxReadsInFlight
                                 && finished.Count < FlashMaxQueuedFrames
                                 && Stopwatch.GetElapsedTime(sliceStart) < s_sweepSlice);
                    }, ct: cancellationToken).ConfigureAwait(false);
                }

                while (finished.Count > 0)
                {
                    await queue.Writer.WriteAsync(finished.Peek(), cancellationToken).ConfigureAwait(false);
                    finished.Dequeue();
                }

                // Only when nothing more can be rendered meanwhile, wait for the oldest read; the dispatcher completes
                // it between its other work.
                if (reads.Count > 0 && (next >= frames.Length || reads.Count >= FlashMaxReadsInFlight))
                {
                    (int index, Task<Bitmap> read) = reads.Peek();
                    Bitmap frame = await read.WaitAsync(cancellationToken).ConfigureAwait(false);
                    reads.Dequeue();
                    finished.Enqueue((index, frame));
                }
            }

            queue.Writer.Complete();
            await measuring.ConfigureAwait(false);
        }
        finally
        {
            queue.Writer.TryComplete();
            while (finished.TryDequeue(out (int Index, Bitmap Frame) item))
            {
                item.Frame.Dispose();
            }

            // A read in flight owns its bitmap until it completes, and the renderer has to outlive the reads on it.
            while (reads.TryDequeue(out (int Index, Task<Bitmap> Read) item))
            {
                try
                {
                    (await item.Read.ConfigureAwait(false)).Dispose();
                }
                catch (Exception)
                {
                    // The failure that ended the sweep is the one to report.
                }
            }

            try
            {
                await measuring.ConfigureAwait(false);
            }
            catch (Exception)
            {
                // Observed here only so that it is not left unobserved; a sweep that finished has seen it above.
            }

            if (renderer is not null)
            {
                // The renderer belongs to the render thread.
                await RenderThread.Dispatcher.InvokeAsync(() => renderer.Dispose()).ConfigureAwait(false);
            }
        }

        return warnings;
    }

    private static long FirstFlashFrameAtOrAfter(MediaTime time, Rational rate)
    {
        // Compare with the actual frame timestamp because FromFrames rounds to a whole flick.
        long frame = time.ToFrame(rate, MidpointRounding.ToNegativeInfinity);
        return MediaTime.FromFrames(frame, rate) < time ? frame + 1 : frame;
    }

    private static void AddFlashRanges(
        List<SceneCheckFinding> findings,
        MediaTime[] times,
        double[] shares,
        int windowFrames,
        double measuredEnd,
