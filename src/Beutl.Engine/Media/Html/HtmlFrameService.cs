using System.Runtime.CompilerServices;
using Beutl.Logging;
using Beutl.Media.Source;
using Microsoft.Extensions.Logging;

namespace Beutl.Media.Html;

/// <summary>
/// Keeps the pages of one provider open and the frames drawn from them, so that a clip asks for a frame as it would of a
/// decoder: by time, and gets the same pixels the next time.
/// </summary>
/// <remarks>
/// <para>
/// A page is shared by every clip that shows the same file at the same size. Drawing one page is serial, since a page is
/// one browser tab, and the frames are kept by the time the page is asked for (a whole number of frames in, at the frame rate
/// of the request, so two rates share a frame only where their times are the same), variables and size, within a budget of
/// memory. The pixels of a frame are shared with the render nodes that draw them, and live until the last of them lets go.
/// </para>
/// <para>
/// Two things make a frame cost less than a render of the page. Where a frame of a scene asks for several renders (the groups of
/// clips that Beutl's own elements split), <see cref="Prefetch"/> starts them together, and a page that is asked for twice at once is
/// opened a second time, in a lane of its own, so that the two renders do not wait for each other; the clip that asks for the frame
/// waits for the render that is under way. And a page that is as it was when it drew a frame is not drawn again: the frame of the earlier
/// time is the frame (<see cref="IHtmlPage.RenderFrameIfChanged"/>), which is why a frame that is still has no cost, and a page that
/// moves is never taken for one that does not, since the page is the one that says it.
/// </para>
/// <para>
/// When a page fails, it is dropped from here, so that the next frame opens it again, in a new browser if that is what
/// the failure ended.
/// </para>
/// </remarks>
internal sealed class HtmlFrameService
{
    private static readonly ConditionalWeakTable<IHtmlPageProvider, HtmlFrameService> s_services = new();
    private static ILogger? s_logger;

    // What a page that is opened with no variables starts with: every variable at its default.
    private const string NoVariables = "{}";

    private readonly IHtmlPageProvider _provider;
    private readonly Lock _lock = new();
    private readonly Dictionary<InstanceKey, PageEntry> _pages = [];
    private readonly Dictionary<FrameKey, DrawingEntry> _drawing = [];
    private readonly Dictionary<DurationKey, double?> _durations = [];
    private readonly Dictionary<(string Folder, string EntryFile), double?> _knownDurations = [];
    private readonly Dictionary<InstanceKey, OpenFailure> _openFailures = [];
    private readonly Dictionary<FrameKey, FrameEntry> _frames = [];
    private readonly Dictionary<OrderKey, ClipsEntry> _paintOrders = [];
    private readonly LinkedList<OrderKey> _recentOrders = new();
    private readonly HashSet<OrderPage> _pagesThatCannotSay = [];
    private readonly LinkedList<FrameKey> _recent = new();
    private readonly Dictionary<Counter<HtmlFrame>, Weight> _weights = new(ReferenceEqualityComparer.Instance);
    private long _frameBytes;
    private long _clock;
    private TimeSpan _extraLaneIdle = TimeSpan.FromSeconds(30);
    private Timer? _idleTimer;

    private HtmlFrameService(IHtmlPageProvider provider) => _provider = provider;

    internal static ILogger Logger => Log.GetLoggerOnceConfigured(ref s_logger, typeof(HtmlFrameService));

    /// <summary>The most memory the frames of one provider may hold, besides the ones that clips are drawing.</summary>
    internal long FrameBudgetBytes { get; set; } = 192L * 1024 * 1024;

    /// <summary>The most pages one provider keeps open; the one used longest ago closes when another needs the room.</summary>
    internal int MaxOpenPages { get; set; } = 6;

    /// <summary>
    /// The most lengths that are kept, one for each set of values that a page was drawn or asked with: the values of a clip that animate are
    /// a set for each frame. They are all let go of when another would be one too many, and a length that is not known is not used, so
    /// that costs a frame that is drawn at the time that was asked for, and not at the end of the page.
    /// </summary>
    internal int MaxDurations { get; set; } = 4096;

    /// <summary>
    /// How many renders of one page can be under way at once: each is a browser tab of its own, opened when a frame asks for two renders
    /// of the page and the tab is not there yet. 1 draws every page in turn, as a page that was never opened twice does. A lane costs the
    /// memory of a page, so a machine with few processors has none besides the first.
    /// </summary>
    internal int MaxLanes { get; set; } = DefaultMaxLanes;

    /// <summary>
    /// Whether a scene frame that asks for several renders has them started together (<see cref="Prefetch"/>); off, each clip draws its own
    /// frame when it is drawn, one after the other, as it did before. <c>BEUTL_HTML_PARALLEL=0</c> turns it off, and leaves one lane.
    /// </summary>
    internal bool Prefetching { get; set; } = Environment.GetEnvironmentVariable("BEUTL_HTML_PARALLEL") != "0";

    /// <summary>The most lanes besides the first ones that a provider keeps open, whatever pages they are of.</summary>
    internal int MaxExtraLanes { get; set; } = 4;

    /// <summary>
    /// How long a lane besides the first goes unused before it is closed to give its memory back. A timer closes it when the time has
    /// passed, so it is closed too where no frame is asked for any more, as after playback stops.
    /// </summary>
    internal TimeSpan ExtraLaneIdle
    {
        get => _extraLaneIdle;
        set
        {
            _extraLaneIdle = value;
            lock (_lock)
            {
                ArmIdleTimer();
            }
        }
    }

    /// <summary>
    /// The most frames that are kept, whatever they weigh. A picture that stands for the frames of other times (<see cref="KeepAlias"/>) is
    /// counted once in bytes, however many times it is kept under, so the bytes alone would never push out the entries of a page that holds
    /// still for a long time.
    /// </summary>
    internal int MaxFrameEntries { get; set; } = 16384;

    /// <summary>
    /// Called with the lane of a tab that is about to be opened, before the thread has the gate of its entry; a test holds the thread here
    /// to close the entry first.
    /// </summary>
    internal Action<int>? BeforeOpening { get; set; }

    /// <summary>
    /// Whether a page that says it is as it was when it drew a frame is taken at its word. <c>BEUTL_HTML_REUSE=0</c> turns it off, for the
    /// engine and the worker alike.
    /// </summary>
    internal bool ReuseFrames { get; set; } = Environment.GetEnvironmentVariable("BEUTL_HTML_REUSE") != "0";

    // BEUTL_HTML_LANES=n sets how many tabs a page may be drawn in; BEUTL_HTML_PARALLEL=0 is one, and no renders started together.
    private static int DefaultMaxLanes
        => Environment.GetEnvironmentVariable("BEUTL_HTML_PARALLEL") == "0"
            ? 1
            : int.TryParse(Environment.GetEnvironmentVariable("BEUTL_HTML_LANES"), out int lanes) && lanes >= 1
                ? Math.Min(lanes, 8)
                : Environment.ProcessorCount >= 12
                    ? 3
                    : Math.Clamp(Environment.ProcessorCount / 2, 1, 2);

    /// <summary>
    /// The most orders of a page's clips that are kept, one for each time a page was asked at; the one used longest ago is let go when
    /// another needs the room. An order is a few numbers, and a second of a page at 60 frames is 60 of them.
    /// </summary>
    internal int MaxPaintOrders { get; set; } = 1024;

    /// <summary>
    /// How long a page that could not be opened is not tried again. Opening one can take as long as a browser's start-up
    /// or a timeout, and every frame of a clip asks for it, so a page that fails is not asked of the browser for each of them.
    /// A browser that is not installed is asked again at once: that is found out without starting anything.
    /// </summary>
    internal TimeSpan OpenRetryDelay { get; set; } = TimeSpan.FromSeconds(3);

    public static HtmlFrameService For(IHtmlPageProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return s_services.GetValue(provider, static p => new HtmlFrameService(p));
    }

    /// <summary>How many tabs of the browser the pages are open in: a page that is drawn in several lanes is open in as many.</summary>
    internal int OpenPageCount
    {
        get
        {
            lock (_lock)
            {
                return _pages.Count;
            }
        }
    }

    internal int CachedFrameCount
    {
        get
        {
            lock (_lock)
            {
                return _frames.Count;
            }
        }
    }

    /// <summary>
    /// Gives the frame of <paramref name="request"/> at <paramref name="seconds"/>, drawing it unless it is kept already.
    /// </summary>
    /// <param name="request">The page and the size it is drawn at.</param>
    /// <param name="revision">Changes when the page's file does, so frames of an earlier file are not given.</param>
    /// <param name="seconds">The time in the page, before it is held to the page's length and to a whole frame.</param>
    /// <param name="frameRate">The frames per second the time is rounded to.</param>
    /// <param name="variablesJson">The variables the page is drawn with, as a JSON object.</param>
    /// <returns>The frame, with a reference that the caller releases.</returns>
    /// <exception cref="HtmlPageException">The page could not be opened or drawn.</exception>
    public Counter<HtmlFrame> GetFrame(
        HtmlPageRequest request, long revision, double seconds, double frameRate, string variablesJson, CancellationToken cancellationToken)
        => GetFrame(request, revision, seconds, frameRate, variablesJson, clipId: null, cancellationToken);

    /// <summary>
    /// Gives one clip of the page of <paramref name="request"/> at <paramref name="seconds"/>, as the frame above does the page.
    /// </summary>
    /// <param name="clipId">
    /// The <c>id</c> of the top-level timed clip to draw alone; empty for the page without its clips; null for the whole page.
    /// Frames of one page are kept apart by it, so each clip has its own.
    /// </param>
    public Counter<HtmlFrame> GetFrame(
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
        string? clipId,
        CancellationToken cancellationToken)
        => GetFrame(request, revision, seconds, frameRate, variablesJson, HtmlClipSet.FromClipId(clipId), cancellationToken);

    /// <summary>
    /// Gives some parts of the page of <paramref name="request"/> at <paramref name="seconds"/>, drawn in one render, as the frame above
    /// does the page.
    /// </summary>
    /// <param name="clips">
    /// What the frame draws: the page without its clips, and the top-level timed clips that the set names, composed by the page.
    /// Null for the whole page. Frames of one page are kept apart by it, so each set has its own.
    /// </param>
    public Counter<HtmlFrame> GetFrame(
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
        HtmlClipSet? clips,
        CancellationToken cancellationToken)
    {
        var page = new PageKey(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, revision);
        double fps = frameRate > 0 && double.IsFinite(frameRate) ? frameRate : 30;
        FrameKey key = MakeKey(page, KnownSeconds(page, variablesJson, seconds), fps, variablesJson, clips);
        if (TryGetCached(key, out Counter<HtmlFrame>? cached))
        {
            return cached;
        }

        // A render of this frame that is under way, started by a scene that knew it would ask for it, is the frame when it ends.
        if (WaitForDrawing(key, cancellationToken) && TryGetCached(key, out cached))
        {
            return cached;
        }

        return Draw(page, request, key, fps, variablesJson, clips, lane: 0, cancellationToken);
    }

    // The time that the page's length, where it is known, holds a frame to.
    private double KnownSeconds(PageKey page, string variablesJson, double seconds)
    {
        lock (_lock)
        {
            return _durations.TryGetValue(new DurationKey(page, variablesJson), out double? known) ? Clamp(seconds, known) : seconds;
        }
    }

    // The length that a page said for these variables when it was drawn or asked with them last, or null: where it said none, has not been
    // asked with them, or the limit let it go. A frame, a frame over a backdrop and a question about the clips are all held to the end of the
    // page by this one lookup, so that they are at the same time; what a tab last loaded is not what it says, since the tab goes from one set
    // of values to another and the clips that ask have each their own.
    private double? KnownDuration(PageKey page, string variablesJson)
    {
        lock (_lock)
        {
            return _durations.GetValueOrDefault(new DurationKey(page, variablesJson));
        }
    }

    /// <summary>One frame that a scene is about to ask for: where it is drawn, and what of it.</summary>
    internal readonly record struct FrameJob(
        HtmlPageRequest Request, long Revision, double Seconds, double FrameRate, string VariablesJson, HtmlClipSet? Clips, CancellationToken CancellationToken);

    /// <summary>
    /// Starts the renders of the frames that a scene is about to ask for, so that they run together, and returns at once: a clip that asks
    /// for one of them waits for it to end, and finds the frame that it made. Frames that are kept already, or are being drawn, are passed
    /// over, and so is a scene that would ask for one frame only, which gains nothing from it.
    /// </summary>
    /// <remarks>
    /// The frames of one page are given the lanes of the page in turn, as many as <see cref="MaxLanes"/> says, so that two groups of clips
    /// of one page, which a Beutl element between them makes, are not drawn one after the other by one browser tab. A frame that fails is
    /// not reported here: the clip that asks for it draws it again, and reports why.
    /// </remarks>
    public void Prefetch(IReadOnlyList<FrameJob> jobs)
    {
        if (!Prefetching || jobs.Count < 2)
        {
            return;
        }

        var wanted = new List<(FrameJob Job, PageKey Page, FrameKey Key, double Fps)>(jobs.Count);
        foreach (FrameJob job in jobs)
        {
            HtmlPageRequest request = job.Request;
            var page = new PageKey(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, job.Revision);
            double fps = job.FrameRate > 0 && double.IsFinite(job.FrameRate) ? job.FrameRate : 30;
            FrameKey key = MakeKey(page, KnownSeconds(page, job.VariablesJson, job.Seconds), fps, job.VariablesJson, job.Clips);
            lock (_lock)
            {
                if (_frames.ContainsKey(key) || _drawing.ContainsKey(key))
                {
                    continue;
                }
            }

            wanted.Add((job, page, key, fps));
        }

        if (wanted.Count < 2 || wanted.Select(static w => w.Key).Distinct().Count() < 2)
        {
            return;
        }

        bool allowWin32Textures = OperatingSystem.IsWindows() && HtmlFrame.CanOpenSharedTextures(HtmlSharedTextureKind.Win32Handle);
        var lanes = new Dictionary<PageKey, int>();
        foreach ((FrameJob job, PageKey page, FrameKey key, double fps) in wanted)
        {
            lanes.TryGetValue(page, out int taken);
            int lane = taken % Math.Max(1, MaxLanes);
            TaskCompletionSource drawing;
            lock (_lock)
            {
                if (_drawing.ContainsKey(key))
                {
                    continue;
                }

                drawing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _drawing[key] = new DrawingEntry(drawing, lane, CanFallbackToLane0: true);
            }

            lanes[page] = taken + 1;
            // A thread of its own: the render waits for the browser, and the clips that wait for it hold the threads of the pool.
            _ = Task.Factory.StartNew(
                () => DrawInBackground(page, job, key, fps, lane, drawing, allowWin32Textures),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Starts rendering upcoming sequential frames of a page on idle open lanes while the caller draws the current frame,
    /// overlapping browser renders across multiple tabs without blocking the current frame.
    /// </summary>
    public void PrefetchAhead(in FrameJob current, IReadOnlyList<FrameJob> ahead)
    {
        int maxLanes = MaxLanes;
        if (!Prefetching || maxLanes < 2 || ahead.Count == 0 || current.CancellationToken.IsCancellationRequested)
        {
            return;
        }

        HtmlPageRequest request = current.Request;
        var page = new PageKey(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, current.Revision);
        double fps = current.FrameRate > 0 && double.IsFinite(current.FrameRate) ? current.FrameRate : 30;
        double? knownDuration = KnownDuration(page, current.VariablesJson);
        double currentSeconds = Clamp(current.Seconds, knownDuration);
        FrameKey currentKey = MakeKey(page, currentSeconds, fps, current.VariablesJson, current.Clips);

        long estimatedBytes = (long)Math.Max(1, Math.Round(request.Width * request.DeviceScaleFactor))
            * (long)Math.Max(1, Math.Round(request.Height * request.DeviceScaleFactor)) * 4L;
        int budgetLanes = estimatedBytes > 0
            ? Math.Min(maxLanes, Math.Max(1, (int)(FrameBudgetBytes / estimatedBytes) - 1))
            : maxLanes;
        if (budgetLanes < 2)
        {
            return;
        }

        var parts = new DrawnKey(current.Clips, current.VariablesJson);
        var pending = new List<(FrameJob Job, FrameKey Key)>(ahead.Count);
        bool currentNeedsLane0;
        int freshDraws;
        lock (_lock)
        {
            if (!_pages.TryGetValue(new InstanceKey(page, 0), out PageEntry? first)
                || !first.IsOpen
                || !first.Page.HasFrameContract)
            {
                return;
            }

            // Static or paused clips reuse frames on lane 0 in ~1 ms; do not open extra tabs or prefetch ahead for them.
            freshDraws = first.GetFreshDraws(parts);
            if (freshDraws < 2)
            {
                return;
            }

            foreach (FrameJob job in ahead)
            {
                if (job.CancellationToken.IsCancellationRequested)
                {
                    break;
                }

                double jobSeconds = Clamp(job.Seconds, knownDuration);
                FrameKey key = MakeKey(page, jobSeconds, fps, job.VariablesJson, job.Clips);
                if (key == currentKey)
                {
                    break;
                }

                if (_frames.ContainsKey(key) || _drawing.ContainsKey(key))
                {
                    continue;
                }

                pending.Add((job, key));
            }

            if (pending.Count == 0)
            {
                return;
            }

            bool pageHasLane0Queued = false;
            foreach ((FrameKey drawingKey, DrawingEntry drawingEntry) in _drawing)
            {
                if (drawingKey.Page != page)
                {
                    continue;
                }

                // Any current-frame Prefetch job (which may use or fall back to lane 0 via GetEntry), or any lookahead job on lane 0, reserves lane 0.
                if (drawingEntry.Lane == 0 || drawingEntry.CanFallbackToLane0)
                {
                    pageHasLane0Queued = true;
                    break;
                }
            }

            currentNeedsLane0 = pageHasLane0Queued
                || (!_frames.ContainsKey(currentKey) && !_drawing.ContainsKey(currentKey));
        }

        // Open extra lanes asynchronously and stagger them (one new tab every 2 fresh frames) so tab startup
        // does not spike contention on short clips or playback bursts; never block the current frame waiting for them.
        int targetLanes = Math.Min(budgetLanes, Math.Min(pending.Count + 1, 1 + (freshDraws / 2)));
        HtmlPageRequest openRequest = request with { VariablesJson = current.VariablesJson };
        for (int lane = 1; lane < targetLanes; lane++)
        {
            _ = TryGetLane(page, lane, openRequest);
        }

        bool allowWin32Textures = OperatingSystem.IsWindows() && HtmlFrame.CanOpenSharedTextures(HtmlSharedTextureKind.Win32Handle);
        foreach ((FrameJob job, FrameKey key) in pending)
        {
            if (job.CancellationToken.IsCancellationRequested)
            {
                break;
            }

            PageEntry? target = null;
            TaskCompletionSource? drawing = null;
            lock (_lock)
            {
                if (_frames.ContainsKey(key) || _drawing.ContainsKey(key))
                {
                    continue;
                }

                int startLane = currentNeedsLane0 ? 1 : 0;
                for (int lane = startLane; lane < budgetLanes; lane++)
                {
                    if (_pages.TryGetValue(new InstanceKey(page, lane), out PageEntry? candidate)
                        && candidate.IsOpen
                        && Volatile.Read(ref candidate.ActiveDraws) == 0)
                    {
                        target = candidate;
                        target.LastUsed = ++_clock;
                        target.LastTick = Environment.TickCount64;
                        Interlocked.Increment(ref target.ActiveDraws);
                        drawing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        _drawing[key] = new DrawingEntry(drawing, lane, CanFallbackToLane0: false);
                        break;
                    }
                }
            }

            if (target is null || drawing is null)
            {
                break;
            }

            PageEntry claimed = target;
            TaskCompletionSource claimedDrawing = drawing;
            _ = Task.Factory.StartNew(
                () => DrawLookaheadInBackground(claimed, page, job, key, fps, claimedDrawing, allowWin32Textures),
                CancellationToken.None,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
    }

    private void DrawInBackground(PageKey page, FrameJob job, FrameKey key, double fps, int lane, TaskCompletionSource drawing, bool allowWin32Textures)
    {
        try
        {
            if (!job.CancellationToken.IsCancellationRequested)
            {
                using IDisposable? scope = allowWin32Textures && OperatingSystem.IsWindows()
                    ? global::Beutl.Graphics.Backend.Vulkan.VulkanWin32SharedTexture.AllowBackgroundOpenScope()
                    : null;
                // The frame is kept; the clip that asks for it takes it from there, and nobody holds it meanwhile.
                Draw(page, job.Request, key, fps, job.VariablesJson, job.Clips, lane, job.CancellationToken).Release();
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "A frame of an HTML page could not be drawn ahead of the clip that asks for it");
        }
        finally
        {
            lock (_lock)
            {
                _drawing.Remove(key);
            }

            drawing.SetResult();
        }
    }

    private void DrawLookaheadInBackground(
        PageEntry entry, PageKey page, FrameJob job, FrameKey key, double fps, TaskCompletionSource drawing, bool allowWin32Textures)
    {
        try
        {
            if (!job.CancellationToken.IsCancellationRequested)
            {
                using IDisposable? scope = allowWin32Textures && OperatingSystem.IsWindows()
                    ? global::Beutl.Graphics.Backend.Vulkan.VulkanWin32SharedTexture.AllowBackgroundOpenScope()
                    : null;
                lock (entry.Gate)
                {
                    if (!entry.IsClosed)
                    {
                        DrawOnEntry(entry, page, key, fps, job.VariablesJson, job.Clips, job.CancellationToken).Release();
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogDebug(ex, "A lookahead frame of an HTML page could not be drawn");
        }
        finally
        {
            Interlocked.Decrement(ref entry.ActiveDraws);
            lock (_lock)
            {
                _drawing.Remove(key);
            }

            drawing.SetResult();
        }
    }

    // Whether a render of the frame was under way, which has ended when this returns.
    private bool WaitForDrawing(FrameKey key, CancellationToken cancellationToken)
    {
        DrawingEntry drawing;
        lock (_lock)
        {
            if (!_drawing.TryGetValue(key, out drawing))
            {
                return false;
            }
        }

        drawing.Done.Task.Wait(cancellationToken);
        return true;
    }

    // Draws the frame of the key on the lane's tab of the page, unless that is kept by the time the tab is free.
    private Counter<HtmlFrame> Draw(
        PageKey page, HtmlPageRequest request, FrameKey key, double fps, string variablesJson, HtmlClipSet? clips, int lane,
        CancellationToken cancellationToken)
    {
        while (true)
        {
            PageEntry entry = GetEntry(page, lane, request with { VariablesJson = variablesJson }, cancellationToken);
            Interlocked.Increment(ref entry.ActiveDraws);
            try
            {
                lock (entry.Gate)
                {
                    if (entry.IsClosed)
                    {
                        // The page was closed to make room, or with the others, while this frame waited for it: ask again.
                        continue;
                    }

                    return DrawOnEntry(entry, page, key, fps, variablesJson, clips, cancellationToken);
                }
            }
            finally
            {
                Interlocked.Decrement(ref entry.ActiveDraws);
            }
        }
    }

    // Under entry.Gate with !entry.IsClosed.
    private Counter<HtmlFrame> DrawOnEntry(
        PageEntry entry, PageKey page, FrameKey key, double fps, string variablesJson, HtmlClipSet? clips,
        CancellationToken cancellationToken)
    {
        // The duration may be known now, if a page said it for these variables while this frame waited for the tab, and a frame
        // past the page's end is the frame at its end. A page can give its length from a variable, and that of other variables
        // is not known.
        double seconds = Clamp(key.Seconds, KnownDuration(page, variablesJson));
        key = MakeKey(page, seconds, fps, variablesJson, clips);
        if (TryGetCached(key, out Counter<HtmlFrame>? cached))
        {
            return cached;
        }

        HtmlFrame? frame;
        Counter<HtmlFrame>? previous = null;
        double? length;
        try
        {
            // The frame that this tab drew of these parts with these variables last, if it is kept and the page had nothing to
            // report when it drew it, is the one that the page is asked to compare itself with.
            var parts = new DrawnKey(clips, variablesJson);
            if (ReuseFrames
                && entry.Page.SupportsReuse
                && entry.Drawn.TryGetValue(parts, out FrameKey drawn)
                && TryGetCachedWithoutWarnings(drawn, out previous))
            {
                frame = entry.Page.RenderFrameIfChanged(key.Seconds, variablesJson, clips, previous.Value, cancellationToken);
                length = RecordDuration(entry, variablesJson);
                if (frame is null)
                {
                    RecordDrawOutcome(page, parts, reused: true);
                    // The page is as it was: the earlier frame is this one, and its reference is the caller's. It is kept as the
                    // frame of this time too, for the clip that waits for a frame drawn ahead; the frame that this tab drew last
                    // is still the earlier one.
                    KeepAlias(key, previous, length);
                    return previous;
                }

                previous.Release();
                previous = null;
            }
            else
            {
                frame = clips is null
                    ? entry.Page.RenderFrame(key.Seconds, variablesJson, (string?)null, cancellationToken)
                    : entry.Page.RenderFrame(key.Seconds, variablesJson, clips, cancellationToken);
                length = RecordDuration(entry, variablesJson);
            }
        }
        catch (OperationCanceledException)
        {
            previous?.Release();
            throw;
        }
        catch (Exception ex) when (ex is not HtmlPageException)
        {
            previous?.Release();
            Drop(entry);
            throw new HtmlPageException($"The page could not be drawn: {ex.Message}", HtmlPageFailure.Failed, ex);
        }
        catch (HtmlPageException)
        {
            previous?.Release();
            Drop(entry);
            throw;
        }

        var drawnParts = new DrawnKey(clips, variablesJson);
        RecordDrawOutcome(page, drawnParts, reused: false);
        // A frame is shared by the clips that draw it, so it is never written again.
        frame.SetImmutable();
        // The counter starts with the cache's reference. The caller's is added before the frame is published: from then on a
        // frame that another page draws, on another thread, can push this one out of the cache, which releases the cache's
        // reference, and a reference added after that would find the bitmap disposed.
        var counter = new Counter<HtmlFrame>(frame, null);
        counter.AddRef();
        try
        {
            Keep(key, counter, frame.ByteCount, length);
        }
        catch
        {
            // Not kept, so the caller will never get the frame: its reference goes, and the cache's too unless the frame got in.
            counter.Release();
            if (!IsKept(key, counter))
            {
                counter.Release();
            }

            throw;
        }

        entry.Remember(drawnParts, key);
        return counter;
    }

    private void RecordDrawOutcome(PageKey page, DrawnKey parts, bool reused)
    {
        lock (_lock)
        {
            if (_pages.TryGetValue(new InstanceKey(page, 0), out PageEntry? first))
            {
                first.RecordFreshDraw(parts, reused);
            }
        }
    }

    /// <summary>
    /// Draws some clips of the page of <paramref name="request"/> at <paramref name="seconds"/> over <paramref name="backdrop"/>, a picture of
    /// what is behind them, as <see cref="IHtmlPage.RenderFrame(double, string?, HtmlClipSet, Bitmap, CancellationToken)"/> does.
    /// </summary>
    /// <param name="clips">The clips to draw, and no page of their own: what the page shows is over the backdrop.</param>
    /// <param name="backdrop">What is behind the clips, as that method asks for it.</param>
    /// <returns>
    /// The frame, with a reference that the caller releases. It is not kept: it holds what was behind the clips at this moment, and the
    /// same page at the same time is over something else the next time it is asked for.
    /// </returns>
    /// <exception cref="HtmlPageException">The page could not be opened or drawn, or cannot be drawn over a backdrop.</exception>
    public Counter<HtmlFrame> GetFrameOver(
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
        HtmlClipSet clips,
        Bitmap backdrop,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(clips);
        ArgumentNullException.ThrowIfNull(backdrop);
        var page = new PageKey(request.Folder, request.EntryFile, request.Width, request.Height, request.DeviceScaleFactor, revision);
        double fps = frameRate > 0 && double.IsFinite(frameRate) ? frameRate : 30;

        lock (_lock)
        {
            if (_durations.TryGetValue(new DurationKey(page, variablesJson), out double? known))
            {
                seconds = Clamp(seconds, known);
            }
        }

        while (true)
        {
            PageEntry entry = GetOrOpenPage(page, request with { VariablesJson = variablesJson }, cancellationToken);
            lock (entry.Gate)
            {
                if (entry.IsClosed)
                {
                    continue;
                }

                // The page is fine; it only cannot do this, so it stays open for the frames that go on without.
                if (!entry.Page.SupportsBackdrop)
                {
                    throw new HtmlPageException("This page cannot draw clips over what is behind them.", HtmlPageFailure.Failed);
                }

                seconds = Clamp(seconds, KnownDuration(page, variablesJson));
                double time = MakeKey(page, seconds, fps, variablesJson, clips).Seconds;
                HtmlFrame frame;
                try
                {
                    frame = entry.Page.RenderFrame(time, variablesJson, clips, backdrop, cancellationToken);
                    RecordDuration(entry, variablesJson);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex) when (ex is not HtmlPageException)
                {
                    Drop(entry);
                    throw new HtmlPageException($"The page could not be drawn: {ex.Message}", HtmlPageFailure.Failed, ex);
                }
                catch (HtmlPageException)
                {
                    Drop(entry);
                    throw;
                }

                frame.SetImmutable();
                return new Counter<HtmlFrame>(frame, null);
            }
        }
    }

    /// <summary>
    /// Says what the page of <paramref name="request"/> knows of its top-level timed clips at <paramref name="seconds"/>: in what order it
    /// paints them, so that clips that sit next to each other on the timeline are drawn together only where the timeline and the page agree
    /// on which is in front, and, if asked, what the style of each does to what is behind it.
    /// </summary>
    /// <param name="includeStyles">
    /// Whether the answer says what the clips' styles do to what is behind them. It costs a read of the computed style of the clips and of
    /// what is in them, so it is asked only where something is drawn under the clips; an answer that was kept without them is asked for
    /// again when they are wanted, and an answer with them serves a question that does not want them.
    /// </param>
    /// <returns>
    /// One entry for each clip that the page has, by its <c>id</c>: where the page paints it, where a greater number is painted above a
    /// smaller one and 0 is a clip that paints nothing at that time. A clip that is not in the answer is one that the page does not know.
    /// Null when the page cannot say, which is not asked again. A page can change how it stacks its clips as it plays (a script that raises
    /// one with <c>z-index</c> at some time), so the answer is the page's at the time that is asked, and is kept for that time and those
    /// variables: a frame that is drawn again is not asked again, and a frame at another time is. It does not depend on the scale a page is
    /// drawn at, so a page of this file that is open at any scale answers.
    /// </returns>
    /// <exception cref="HtmlPageException">The page could not be opened or asked.</exception>
    public IReadOnlyDictionary<string, HtmlClipPaintInfo>? GetClips(
        HtmlPageRequest request,
        long revision,
        double seconds,
        double frameRate,
        string variablesJson,
